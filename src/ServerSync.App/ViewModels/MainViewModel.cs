using System.IO;
using System.Collections.ObjectModel;
using Microsoft.Win32;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Git;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using ServerSync.Core.Safety;
using ServerSync.Core.Scanning;
using ServerSync.Core.Services;
using ServerSync.Core.Terminal;
using ServerSync.App.Views;

// System.Windows 引入了 Shapes.Path，与 IO.Path 冲突
using IOPath = System.IO.Path;

namespace ServerSync.App.ViewModels;

/// <summary>差异列表中的一行。</summary>
public sealed partial class ChangeRowViewModel(FileChange change) : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected = true;

    public FileChange Change { get; } = change;

    public string Path => Change.Path;

    public bool IsDir => Change.IsDir;

    public string KindGlyph => Change.Kind switch
    {
        ChangeKind.Add => "+",
        ChangeKind.Modify => "~",
        ChangeKind.Delete => "×",
        ChangeKind.Conflict => "!",
        _ => "·",
    };

    public string KindColor => Change.Kind switch
    {
        ChangeKind.Add => "#3B6D11",
        ChangeKind.Modify => "#185FA5",
        ChangeKind.Delete => "#A32D2D",
        ChangeKind.Conflict => "#BA7517",
        _ => "#6B6B66",
    };

    public string DirectionGlyph => Change.Flow switch
    {
        ChangeFlow.LocalToRemote => "→",
        ChangeFlow.RemoteToLocal => "←",
        _ => "·",
    };

    public string SizeText => Change.IsDir
        ? "—"
        : FormatBytes(Change.SourceBytes);

    public string MtimeText => Change.SourceMtime?.LocalDateTime.ToString("MM-dd HH:mm") ?? "";

    public string? Note => Change switch
    {
        { IsSensitive: true } => "敏感文件，需放行",
        { IsLocked: true } => "被占用",
        { IsCaseConflict: true } => "大小写冲突",
        _ => null,
    };

    public bool HasNote => Note is not null;

    internal static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:N1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:N2} GB",
    };
}

/// <summary>冲突裁决行。四选一。</summary>
public sealed partial class ConflictRowViewModel(ConflictItem item) : ObservableObject
{
    [ObservableProperty]
    private ConflictResolution _resolution = ConflictResolution.Unresolved;

    public ConflictItem Item { get; } = item;

    public string Path => Item.Path;

    public string KindText => Item.Kind switch
    {
        ConflictKind.BothModified => "两端都改了",
        ConflictKind.BothAdded => "两端都新建了",
        ConflictKind.DeletedVsModified => "一端删除、一端修改",
        _ => Item.Kind.ToString(),
    };

    public string LocalInfo => Item.Local is null
        ? "（已删除）"
        : $"{ChangeRowViewModel.FormatBytes(Item.Local.Size)}  " +
          $"{DateTimeOffset.FromUnixTimeMilliseconds(Item.Local.MtimeMs).LocalDateTime:MM-dd HH:mm}";

    public string RemoteInfo => Item.Remote is null
        ? "（已删除）"
        : $"{ChangeRowViewModel.FormatBytes(Item.Remote.Size)}  " +
          $"{DateTimeOffset.FromUnixTimeMilliseconds(Item.Remote.MtimeMs).LocalDateTime:MM-dd HH:mm}";

    public bool IsResolved => Resolution != ConflictResolution.Unresolved;

    partial void OnResolutionChanged(ConflictResolution value)
    {
        Item.Resolution = value;
        OnPropertyChanged(nameof(IsResolved));
    }
}

/// <summary>历史列表中的一行，负责把状态库里的内部字段转换成用户可读文本。</summary>
public sealed class HistoryRowViewModel(HistoryEntry entry, string workspaceName)
{
    private static readonly IReadOnlyDictionary<string, string> ActionNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Check Status"] = "检查连接",
            ["Realtime"] = "实时同步",
            ["Manual"] = "手动同步",
            ["Mirror"] = "镜像同步",
            ["Bootstrap"] = "首包下载",
            ["BootstrapUpload"] = "首包上传",
            ["OpenClaude"] = "启动 Claude",
            ["SaveSettings"] = "保存设置",
            ["SafetyHalt"] = "安全暂停",
            ["FileDropAlert"] = "文件骤降告警",
        };

    private static readonly IReadOnlyDictionary<string, string> ResultNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OK"] = "成功",
            ["Success"] = "成功",
            ["Failed"] = "失败",
            ["Warning"] = "告警",
            ["Halted"] = "已暂停",
            ["Suspicious"] = "可疑",
        };

    public string TimeText => Entry.OccurredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    public string WorkspaceText => string.IsNullOrWhiteSpace(WorkspaceName) ? "全局" : WorkspaceName;

    public string ActionText => ActionNames.TryGetValue(Entry.Action, out var name)
        ? name
        : Entry.Action;

    public string ResultText => ResultNames.TryGetValue(Entry.Result, out var name)
        ? name
        : Entry.Result;

    public string ResultColor => Entry.Result.ToLowerInvariant() switch
    {
        "ok" or "success" => "#3B6D11",
        "warning" or "suspicious" or "halted" => "#BA7517",
        "failed" => "#A32D2D",
        _ => "#6B6B66",
    };

    public string DetailsText => Entry.Details ?? string.Empty;

    private HistoryEntry Entry { get; } = entry;

    private string WorkspaceName { get; } = workspaceName;
}

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ConfigStore _configStore;
    private readonly WorkspaceRepository _repo;
    private readonly StateStore _state;
    private readonly SshEnvironment _sshEnv;

    private MutagenBridge? _bridge;
    private SessionMonitor? _monitor;
    private SafetyBridge? _safety;
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _claudeSessionProbeCts;
    private CancellationTokenSource? _remoteRootProbeCts;
    private bool _isRefreshingWorkspaceItem;
    private bool _isRefreshingRemoteSubdirs;
    private ulong _engineExcludedConflictCount;
    private string? _displayedHealthKey;
    private CancellationTokenSource? _connectionCheckCts;

    public MainViewModel()
    {
        _configStore = new ConfigStore();
        _repo = new WorkspaceRepository(_configStore);
        _state = new StateStore(StateStore.DefaultPath);
        _sshEnv = SshConfigReader.Inspect();

        var configuredTtmuxPath = _repo.Config.TtmuxPath;
        MutagenPath = ToolLocator.FindMutagen();
        TtmuxPathEditor = configuredTtmuxPath ?? string.Empty;
        TtmuxPath = ToolLocator.FindTtmux(configuredTtmuxPath);

        if (MutagenPath is not null)
        {
            _bridge = new MutagenBridge(MutagenPath);
            _safety = new SafetyBridge(_bridge, _state);
        }

        foreach (var ws in _repo.Workspaces)
        {
            Workspaces.Add(ws);
        }

        SelectedWorkspace = _repo.Current;
        LoadHistoryRows();
        RefreshEnvironmentStatus();

        // 对齐原版 .task { await checkStatus(showResult: false) }：启动时静默体检一次
        _ = CheckConnectionCoreAsync(showResult: false);
    }

    // ---------- 环境 ----------

    public string? MutagenPath { get; }

    [ObservableProperty]
    private string? _ttmuxPath;

    [ObservableProperty]
    private string _ttmuxPathEditor = string.Empty;

    public SshEnvironment SshEnv => _sshEnv;

    public bool IsEngineReady => MutagenPath is not null;

    [ObservableProperty]
    private string _environmentSummary = string.Empty;

    [ObservableProperty]
    private bool _hasBlockers;

    public ObservableCollection<string> Blockers { get; } = [];

    private void RefreshEnvironmentStatus()
    {
        Blockers.Clear();

        if (MutagenPath is null)
        {
            Blockers.Add("未找到 mutagen.exe —— 同步功能不可用");
        }

        if (TtmuxPath is null)
        {
            Blockers.Add("未找到 ttmux.exe —— 无法拉起 Claude 会话");
        }

        if (_sshEnv.SshPath is null)
        {
            Blockers.Add("未找到 ssh.exe");
        }

        HasBlockers = Blockers.Count > 0;
        EnvironmentSummary = HasBlockers
            ? $"{Blockers.Count} 项待处理"
            : "环境就绪";
    }

    // ---------- 连接体检（对齐原版 checkStatus + statusSection） ----------

    public ObservableCollection<HealthCheckItem> HealthItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionDisplayLabel))]
    private string _connectionLabel = "未检查";

    public string ConnectionDisplayLabel => IsChecking
        ? (HealthItems.Count > 0 ? "复查中…" : "检查中…") : ConnectionLabel;

    [ObservableProperty]
    private string _connectionCheckedAtText = string.Empty;

    private void DisplayConnectionCheck(string key, SavedConnectionCheck check, bool historical)
    {
        _displayedHealthKey = key;
        HealthItems.Clear();
        foreach (var item in check.Health.Items)
        {
            HealthItems.Add(item);
        }

        ConnectionLabel = (historical ? "上次" : "") + check.Health.Label;
        ConnectionCheckedAtText = $"检查于 {check.CheckedAt.LocalDateTime:MM-dd HH:mm:ss}";
        RemoteDirectoryMissing = SelectedWorkspace is { } ws && HealthService.DirectoryToCheck(ws) is not null &&
            check.Health.SshOk && !check.Health.RemoteDirectoryExists;
    }

    private void RestoreConnectionCheck()
    {
        var key = SelectedWorkspace is { } ws ? SavedConnectionCheck.EndpointKey(ws) : null;
        OnPropertyChanged(nameof(ShowCreateRemoteDirectory));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        if (key is not null && key == _displayedHealthKey)
        {
            return;
        }

        if (_connectionCheckCts is { } previous)
        {
            _connectionCheckCts = null;
            previous.Cancel();
            IsChecking = false;
        }
        var saved = key is null ? null : _state.GetConnectionCheck(key);
        if (saved is not null)
        {
            DisplayConnectionCheck(key!, saved, historical: true);
            return;
        }

        _displayedHealthKey = key;
        HealthItems.Clear();
        ConnectionLabel = "未检查";
        ConnectionCheckedAtText = string.Empty;
        RemoteDirectoryMissing = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionDisplayLabel), nameof(DisplayStatusMessage))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCreateRemoteDirectory), nameof(CanCreateRemoteDirectory))]
    private bool _remoteDirectoryMissing;

    [ObservableProperty]
    private bool _isCreatingRemoteDirectory;

    // 同步页与工作区页共用的路径、会话编辑值。
    [ObservableProperty]
    private string _localPathEditor = string.Empty;

    [ObservableProperty]
    private string _remotePathEditor = string.Empty;

    [ObservableProperty]
    private string _remoteSessionIdEditor = string.Empty;

    [ObservableProperty]
    private string _claudeSessionIdEditor = string.Empty;

    public ObservableCollection<ClaudeSessionInfo> ClaudeSessions { get; } = [];

    [ObservableProperty]
    private ClaudeSessionInfo? _selectedClaudeSession;

    [ObservableProperty]
    private bool _isRefreshingClaudeSessions;

    [ObservableProperty]
    private bool _needsSessionDirectoryConfirmation;

    [ObservableProperty]
    private string _sessionDirectoryHint = "可直接启动/恢复 Claude，无需设置同步目录；需要同步时再保存目录，已使用过的会话会自动恢复";

    public bool CanSelectClaudeSession => !IsBusy;

    partial void OnNeedsSessionDirectoryConfirmationChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanBootstrap));
        OnPropertyChanged(nameof(CanScan));
        RefreshCommands();
    }

    [ObservableProperty]
    private bool _isDetectingRemoteRoot;

    /// <summary>连接体检只依赖 SSH 和远端 Claude，不应被 Mutagen 状态阻塞。</summary>
    public bool CanCheckConnection =>
        SelectedWorkspace is not null && !IsBusy && !IsChecking && !IsCreatingRemoteDirectory;

    public bool CanBrowseRemoteDirectory =>
        SelectedWorkspace is not null && !IsBusy && !IsChecking &&
        !IsCreatingRemoteDirectory && !IsDetectingRemoteRoot;

    /// <summary>远端目录缺失时允许用户创建目标目录，不移动旧目录。</summary>
    public bool ShowCreateRemoteDirectory => SelectedWorkspace is { } ws &&
        (RemoteDirectoryMissing || HealthService.DirectoryToCheck(ws) is null);

    public bool CanCreateRemoteDirectory => ShowCreateRemoteDirectory && CanBrowseRemoteDirectory;

    /// <summary>只要已有工作区和 SSH，就允许重新探测容器内历史会话。</summary>
    public bool CanRefreshClaudeSessions =>
        SelectedWorkspace is not null && !IsBusy && !IsChecking &&
        !IsRefreshingClaudeSessions;

    /// <summary>已有 SSH 工作区即可探测登录用户的远端根目录。</summary>
    public bool CanDetectRemoteRoot =>
        SelectedWorkspace is not null && !IsBusy && !IsChecking &&
        !IsDetectingRemoteRoot;

    /// <summary>
    /// 扫描会启动本地枚举和远端 SSH 枚举。连接体检、会话探测或目录浏览进行时，
    /// 不允许再启动第二组远端操作，避免 ssh.exe 竞争和远端容器瞬时负载升高。
    /// </summary>
    public bool CanScan =>
        SelectedWorkspace is not null && !IsBusy && !IsChecking && !NeedsSessionDirectoryConfirmation &&
        !IsRefreshingClaudeSessions && !IsDetectingRemoteRoot &&
        !IsCreatingRemoteDirectory && !IsScanningRemote && !IsCreatingSubdir;

    partial void OnIsCheckingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDetectRemoteRoot));
        OnPropertyChanged(nameof(CanBrowseRemoteDirectory));
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        OnPropertyChanged(nameof(CanRefreshClaudeSessions));
        OnPropertyChanged(nameof(CanScan));
    }

    partial void OnIsCreatingRemoteDirectoryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBrowseRemoteDirectory));
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        OnPropertyChanged(nameof(CanScan));
    }

    partial void OnIsRefreshingClaudeSessionsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRefreshClaudeSessions));
        OnPropertyChanged(nameof(CanScan));
    }

    partial void OnIsDetectingRemoteRootChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBrowseRemoteDirectory));
        OnPropertyChanged(nameof(CanDetectRemoteRoot));
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        OnPropertyChanged(nameof(CanScan));
    }

    public string BoundSessionLabel => SelectedClaudeSession?.TitleText ??
        (string.IsNullOrWhiteSpace(ClaudeSessionIdEditor) ? "新会话" : ClaudeSessionIdEditor);
    partial void OnSelectedClaudeSessionChanged(ClaudeSessionInfo? value) => OnPropertyChanged(nameof(BoundSessionLabel));
    partial void OnClaudeSessionIdEditorChanged(string value) => OnPropertyChanged(nameof(BoundSessionLabel));

    private List<ClaudeSessionInfo> SessionRows(Workspace ws, IEnumerable<ClaudeSessionInfo> sessions)
    {
        var rows = sessions.ToList();
        foreach (var saved in Workspaces.Where(w => string.Equals(w.SshHost, ws.SshHost, StringComparison.OrdinalIgnoreCase) &&
            w.SshUser == ws.SshUser && w.SshPort == ws.SshPort && w.ClaudeCommand == ws.ClaudeCommand))
        {
            if (!Guid.TryParseExact(saved.ClaudeSessionId, "D", out var uuid)) { continue; }
            var index = rows.FindIndex(s => s.Id.Equals(saved.ClaudeSessionId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                rows.Add(new ClaudeSessionInfo(uuid.ToString("D"), DateTimeOffset.MinValue, "工作区：" + saved.Name, HasTranscript: false));
            else {
                var row = rows[index];
                rows[index] = row with { Title = row.UsesFallbackName || string.IsNullOrWhiteSpace(row.Title) ? "工作区：" + saved.Name : row.Title,
                    Aliases = [.. row.Aliases ?? [], saved.Name, row.Title ?? ""] };
            }
        }
        return rows;
    }

    [RelayCommand]
    private async Task ChooseClaudeSessionAsync()
    {
        if (SelectedWorkspace is not { } ws || IsBusy) { return; }
        if (ClaudeSessions.Count == 0) { await RefreshClaudeSessionsCoreAsync(showError: true); }
        if (SelectedWorkspace != ws || IsBusy) { return; }
        var rows = SessionRows(ws, ClaudeSessions);
        var owner = Application.Current.Windows.OfType<MainWindow>()
            .FirstOrDefault(w => w.IsVisible && ReferenceEquals(w.DataContext, this));
        var picker = new ClaudeSessionPicker(rows, ws.ClaudeSessionId) { Owner = owner };
        if (picker.ShowDialog() != true || SelectedWorkspace != ws || IsBusy) { return; }
        var id = picker.ConfirmedId;
        SelectedClaudeSession = rows.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (ws.ClaudeSessionId.Equals(id, StringComparison.OrdinalIgnoreCase)) { return; }
        var oldLocal = ws.LocalPath;
        var oldRemote = ws.RemotePath;
        ws.ConfirmClaudeBinding(id);
        ClaudeSessionIdEditor = id;
        _repo.Upsert(ws);
        RefreshWorkspaceItem(ws);
        if (!ws.SessionPathsPending)
        {
            if (!string.Equals(oldLocal, ws.LocalPath, StringComparison.OrdinalIgnoreCase) || oldRemote != ws.RemotePath)
            {
                _state.ClearEndpointFingerprints(ws.Id);
                _state.InvalidateSnapshotsForPathChange(ws.Id);
            }
            LocalPathEditor = ws.LocalPath;
            RemotePathEditor = ws.RemotePath;
            RemoteScanRoot = ws.RemoteRootPath;
            RemoteSessionIdEditor = ws.RemoteSessionId;
            NeedsSessionDirectoryConfirmation = false;
            SessionDirectoryHint = "已自动恢复此会话上次保存的同步目录；手动修改后点击“保存同步路径”更新记忆";
            RestoreConnectionCheck();
        }
        else
        {
            // 新会话不能悄悄沿用另一个会话的目录；保存确认后才允许同步。
            LocalPathEditor = string.Empty;
            RemotePathEditor = string.Empty;
            RemoteSessionIdEditor = string.Empty;
            NeedsSessionDirectoryConfirmation = true;
            SessionDirectoryHint = "可直接启动/恢复此会话；如需同步，请选择本地和远端目录，再点击“保存同步路径”";
            RestoreConnectionCheck();
        }

        ClearPlan();
        StatusMessage = SessionDirectoryHint;
    }

    [RelayCommand]
    private Task CheckConnectionAsync() => CheckConnectionCoreAsync(showResult: true);

    private async Task CheckConnectionCoreAsync(bool showResult)
    {
        if (SelectedWorkspace is not { } ws || IsChecking)
        {
            return;
        }

        // 检查使用不可变的目标副本，避免等待期间切换工作区或路径后串台。
        var target = new Workspace
        {
            Id = ws.Id, Name = ws.Name, SshHost = ws.SshHost,
            SshUser = ws.SshUser, SshPort = ws.SshPort,
            LocalPath = ws.LocalPath, RemotePath = ws.RemotePath,
            ClaudeWorkingDir = ws.ClaudeWorkingDir, ClaudeCommand = ws.ClaudeCommand,
            RemoteClaudeConfigDir = ws.RemoteClaudeConfigDir,
            SessionPathsPending = ws.SessionPathsPending,
        };
        var key = SavedConnectionCheck.EndpointKey(target);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _connectionCheckCts = budget;
        IsChecking = true;
        WorkspaceHealth? completed = null;
        string? error = null;

        try
        {
            var health = await new HealthService()
                .CheckAsync(target, ct: budget.Token).ConfigureAwait(true);
            budget.Token.ThrowIfCancellationRequested();
            var check = new SavedConnectionCheck(DateTimeOffset.UtcNow, health);
            _state.SaveConnectionCheck(key, check);

            _state.AppendHistory(
                ws.Id, "Check Status",
                health.SshOk ? "Success" : "Failed",
                string.Join("\n", health.Items.Select(i => $"{i.Name}: {i.Detail}")));
            LoadHistoryRows();

            if (SelectedWorkspace is not { } current || SavedConnectionCheck.EndpointKey(current) != key)
            {
                return;
            }

            DisplayConnectionCheck(key, check, historical: false);
            completed = health;

            StatusMessage = health.Health == ConnectionHealth.Healthy
                ? $"{ws.Name} {health.Label}"
                : string.Join("；", health.Items.Where(i => !i.Ok).Select(i => $"{i.Name} {i.Detail}"));
        }
        catch (Exception ex)
        {
            if (_connectionCheckCts != budget || SelectedWorkspace is not { } current || SavedConnectionCheck.EndpointKey(current) != key)
            {
                return;
            }

            ConnectionLabel = "检查失败";
            RemoteDirectoryMissing = false;
            error = ex is OperationCanceledException ? "连接检查超时，请重试" : $"体检失败：{ex.Message}";
            StatusMessage = error;
        }
        finally
        {
            if (_connectionCheckCts == budget)
            {
                _connectionCheckCts = null;
                IsChecking = false;
            }
        }
        if (!showResult) { return; }
        if (completed is not null) { ShowHealthMessage(ws, completed); }
        else if (error is not null) { MessageBox.Show(error, $"{ws.Name} 连接状态", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static void ShowHealthMessage(Workspace ws, WorkspaceHealth health)
    {
        var details = string.Join(
            Environment.NewLine,
            health.Items.Select(item => $"{item.Symbol} {item.Name}：{item.Detail}"));
        var text = $"整体状态：{health.Label}{Environment.NewLine}{details}";
        var icon = health.Health == ConnectionHealth.Healthy
            ? MessageBoxImage.Information
            : MessageBoxImage.Warning;

        MessageBox.Show(
            text,
            $"{ws.Name} 连接状态",
            MessageBoxButton.OK,
            icon);
    }

    [RelayCommand]
    private async Task CreateRemoteDirectoryAsync()
    {
        if (SelectedWorkspace is not { } ws || !CanCreateRemoteDirectory)
        {
            return;
        }

        if (HealthService.DirectoryToCheck(ws) is null)
        {
            PickRemoteDirectory(ws, create: true);
            return;
        }
        var key = SavedConnectionCheck.EndpointKey(ws);
        IsCreatingRemoteDirectory = true;
        StatusMessage = $"创建远端目录 {ws.EffectiveClaudePath}…";

        try
        {
            await new RemoteDirectoryBrowser()
                .EnsurePathAsync(ws).ConfigureAwait(true);

            if (SelectedWorkspace is not { } current || SavedConnectionCheck.EndpointKey(current) != key) { return; }
            StatusMessage = $"已创建 {ws.EffectiveClaudePath}，正在复查连接…";
            await CheckConnectionCoreAsync(showResult: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusMessage = $"创建远端目录失败：{ex.Message}";
        }
        finally
        {
            IsCreatingRemoteDirectory = false;
        }
    }

    // ---------- 同步路径与会话配置 ----------

    /// <summary>打开 Windows 文件夹选择器，只修改编辑框，保存后才写入工作区。</summary>
    [RelayCommand]
    private void ChooseLocalDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择本地同步目录",
            Multiselect = false,
        };

        if (Directory.Exists(LocalPathEditor))
        {
            dialog.FolderName = LocalPathEditor;
        }

        if (dialog.ShowDialog() == true)
        {
            LocalPathEditor = dialog.FolderName;
            StatusMessage = "本地目录已选择，请点击“保存同步路径”应用";
        }
    }

    /// <summary>打开 SSH 远端目录浏览器，只修改编辑框，保存后才写入工作区。</summary>
    [RelayCommand]
    private void ChooseRemoteDirectory()
    {
        if (SelectedWorkspace is not { } ws)
        {
            StatusMessage = "请先选择工作区";
            return;
        }

        PickRemoteDirectory(ws, create: false);
    }

    private void PickRemoteDirectory(Workspace ws, bool create)
    {
        var picker = new RemoteDirectoryPickerWindow(
            ws,
            string.IsNullOrWhiteSpace(RemoteScanRoot) ? ws.RemoteRootPath : RemoteScanRoot,
            RemotePathEditor, create);

        if (Application.Current?.MainWindow is { } owner && !ReferenceEquals(owner, picker))
        {
            picker.Owner = owner;
        }

        if (picker.ShowDialog() == true && SelectedWorkspace == ws)
        {
            RemotePathEditor = picker.SelectedPath;
            RemoteScanRoot = picker.BrowseRootPath;
            StatusMessage = "远端目录已选择，请点击“保存同步路径”应用";
        }
    }

    /// <summary>选择本机 ttmux.exe；只修改编辑框，保存后才应用。</summary>
    [RelayCommand]
    private void ChooseTtmuxPath()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 ttmux.exe",
            Filter = "ttmux.exe|ttmux.exe|可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            CheckPathExists = true,
            Multiselect = false,
        };

        if (File.Exists(TtmuxPathEditor))
        {
            dialog.FileName = TtmuxPathEditor;
        }

        if (dialog.ShowDialog() == true)
        {
            TtmuxPathEditor = dialog.FileName;
            StatusMessage = "ttmux 路径已选择，请点击“保存 ttmux 路径”应用";
        }
    }

    /// <summary>保存全局（当前 Windows 用户）使用的本机 ttmux 路径。</summary>
    [RelayCommand]
    private void SaveTtmuxPath()
    {
        var input = TtmuxPathEditor.Trim();
        if (input.Length == 0)
        {
            _repo.SaveSettings(config => config.TtmuxPath = null);
            TtmuxPath = ToolLocator.FindTtmux();
            RefreshEnvironmentStatus();
            StatusMessage = TtmuxPath is null
                ? "已恢复自动探测，但仍未找到 ttmux.exe"
                : $"已恢复自动探测：{TtmuxPath}";
            return;
        }

        var resolved = ToolLocator.ResolveConfiguredTtmuxPath(input);
        if (resolved is null)
        {
            StatusMessage = "ttmux 路径无效：请选择存在的 ttmux.exe，或输入包含 ttmux.exe 的目录；清空后可恢复自动探测";
            return;
        }

        _repo.SaveSettings(config => config.TtmuxPath = resolved);
        TtmuxPathEditor = resolved;
        TtmuxPath = resolved;
        RefreshEnvironmentStatus();
        StatusMessage = $"ttmux 路径已保存：{resolved}";
    }

    /// <summary>保存同步页和工作区页共用的路径、tmux 名称及 Claude 会话 ID。</summary>
    [RelayCommand]
    private void ApplyWorkspaceSettings()
    {
        if (!TryApplyWorkspaceSettings(out var error))
        {
            StatusMessage = error!;
            return;
        }

        StatusMessage = "同步路径和会话设置已保存，扫描与启动将使用新配置";
    }

    private bool TryApplyWorkspaceSettings(out string? error)
    {
        error = null;
        if (SelectedWorkspace is not { } ws)
        {
            error = "请先选择工作区";
            return false;
        }

        var local = LocalPathEditor.Trim();
        if (local.Length == 0)
        {
            error = "本地同步目录不能为空";
            return false;
        }

        string remote;
        try
        {
            remote = NormalizeRemotePath(RemotePathEditor);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        string remoteRoot;
        try
        {
            var rootEditor = string.IsNullOrWhiteSpace(RemoteScanRoot)
                ? (string.IsNullOrWhiteSpace(ws.RemoteRootPath) ? remote : ws.RemoteRootPath)
                : RemoteScanRoot;
            remoteRoot = NormalizeRemotePath(rootEditor);
        }
        catch (ArgumentException ex)
        {
            error = $"远端浏览根目录无效：{ex.Message}";
            return false;
        }

        string localFullPath;
        try
        {
            localFullPath = IOPath.GetFullPath(local);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            error = $"本地同步目录无效：{ex.Message}";
            return false;
        }
        var syncPathsChanged =
            !string.Equals(ws.LocalPath, localFullPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ws.RemotePath, remote, StringComparison.Ordinal);
        ws.RememberClaudeSessionPaths();
        ws.LocalPath = localFullPath;
        ws.RemotePath = remote;
        ws.RemoteRootPath = remoteRoot;
        ws.ClaudeWorkingDir = string.Empty;
        ws.RemoteSessionId = RemoteSessionIdEditor.Trim();
        ws.SessionPathsPending = false;
        ws.RememberClaudeSessionPaths();
        NeedsSessionDirectoryConfirmation = false;
        SessionDirectoryHint = string.IsNullOrWhiteSpace(ws.ClaudeSessionId)
            ? "当前目录已保存；选择历史会话后可保存独立的目录组合"
            : "已记住此会话的同步目录；下次切回时自动恢复";

        if (syncPathsChanged)
        {
            _state.ClearEndpointFingerprints(ws.Id);
            _state.InvalidateSnapshotsForPathChange(ws.Id);
        }

        _repo.Upsert(ws);
        RefreshWorkspaceItem(ws);
        OnPropertyChanged(nameof(SelectedWorkspace));

        LocalPathEditor = ws.LocalPath;
        RemotePathEditor = ws.RemotePath;
        RemoteSessionIdEditor = ws.RemoteSessionId;
        ClaudeSessionIdEditor = ws.ClaudeSessionId;
        RemoteScanRoot = ws.RemoteRootPath;
        RemoteSubdirs.Clear();
        SelectedRemoteSubdir = null;
        RestoreConnectionCheck();
        ClearPlan();
        return true;
    }

    /// <summary>读取用户输入的远端 POSIX 路径，防止空路径被当成当前目录。</summary>
    private static string NormalizeRemotePath(string? value)
    {
        var path = value?.Trim().Replace('\\', '/') ?? string.Empty;
        if (path.Length == 0)
        {
            throw new ArgumentException("远端同步目录不能为空");
        }

        if (!path.StartsWith('/') && !path.StartsWith("~/", StringComparison.Ordinal) && path != "~")
        {
            throw new ArgumentException("远端同步目录必须是绝对路径或以 ~/ 开头");
        }

        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    /// <summary>手动或切换工作区时，通过 SSH 读取远端登录用户的根目录。</summary>
    [RelayCommand]
    private Task DetectRemoteRootAsync() =>
        DetectRemoteRootCoreAsync(SelectedWorkspace, autoUpdateDefault: true, showError: true);

    private async Task DetectRemoteRootCoreAsync(
        Workspace? workspace,
        bool autoUpdateDefault,
        bool showError)
    {
        if (workspace is null)
        {
            return;
        }

        _remoteRootProbeCts?.Cancel();
        _remoteRootProbeCts?.Dispose();
        var probeCts = new CancellationTokenSource();
        _remoteRootProbeCts = probeCts;
        IsDetectingRemoteRoot = true;

        try
        {
            var managedRoot = WorkspacePathMigration.ManagedRootFor(workspace);
            if (managedRoot is null && WorkspacePathMigration.UsesManagedRuntime(workspace))
            {
                throw new InvalidOperationException("请配置受控工作区在 SSH 主机上的根目录；不会把登录用户的主目录当作容器挂载点。");
            }
            var root = managedRoot ?? await new RemoteRootProbe()
                    .DetectAsync(workspace, ct: probeCts.Token)
                    .ConfigureAwait(true);

            var replaceLegacyDefault = autoUpdateDefault && !WorkspacePathMigration.UsesManagedRuntime(workspace) &&
                string.IsNullOrWhiteSpace(workspace.RemoteRootPath) &&
                IsLegacySharedDefault(workspace.RemotePath);

            workspace.RemoteRootPath = root;
            if (replaceLegacyDefault)
            {
                workspace.RemotePath = root;
                workspace.ClaudeWorkingDir = string.Empty;
            }

            _repo.Upsert(workspace);
            RefreshWorkspaceItem(workspace);

            if (SelectedWorkspace?.Id == workspace.Id)
            {
                if (replaceLegacyDefault)
                {
                    RemotePathEditor = workspace.RemotePath;
                    RestoreConnectionCheck();
                    ClearPlan();
                }

                RemoteScanRoot = workspace.RemoteRootPath;
                _isRefreshingRemoteSubdirs = true;
                try
                {
                    RemoteSubdirs.Clear();
                    SelectedRemoteSubdir = RemoteChildName(
                        workspace.RemoteRootPath, workspace.RemotePath);
                }
                finally
                {
                    _isRefreshingRemoteSubdirs = false;
                }
                OnPropertyChanged(nameof(SelectedWorkspace));
            }

            if (showError)
            {
                StatusMessage = replaceLegacyDefault
                    ? $"已探测远端根目录：{root}，同步目录已更新"
                    : $"已探测远端根目录：{root}";
            }
        }
        catch (OperationCanceledException)
        {
            // 切换工作区时取消旧探测，不提示过期错误。
        }
        catch (Exception ex)
        {
            if (showError)
            {
                StatusMessage = $"探测远端根目录失败：{ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_remoteRootProbeCts, probeCts))
            {
                _remoteRootProbeCts = null;
                IsDetectingRemoteRoot = false;
            }

            probeCts.Dispose();
        }
    }

    private static bool IsLegacySharedDefault(string path)
    {
        if (WorkspacePathMigration.ConfiguredManagedRoot.Length == 0) { return false; }
        var normalized = path.TrimEnd('/');
        return string.Equals(
                   normalized,
                   WorkspacePathMigration.ConfiguredManagedRoot,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   normalized,
                   $"{WorkspacePathMigration.ConfiguredManagedRoot}/claude",
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>重新查询当前工作区容器内的 Claude 历史会话。</summary>
    [RelayCommand]
    private Task RefreshClaudeSessionsAsync() => RefreshClaudeSessionsCoreAsync(showError: true);

    private async Task RefreshClaudeSessionsCoreAsync(bool showError)
    {
        if (SelectedWorkspace is not { } ws)
        {
            return;
        }

        _claudeSessionProbeCts?.Cancel();
        _claudeSessionProbeCts?.Dispose();
        var probeCts = new CancellationTokenSource();
        _claudeSessionProbeCts = probeCts;
        IsRefreshingClaudeSessions = true;

        try
        {
            var sessions = await new ClaudeSessionService()
                .ListAsync(ws, ct: probeCts.Token).ConfigureAwait(true);

            if (SelectedWorkspace?.Id != ws.Id || _claudeSessionProbeCts != probeCts || probeCts.IsCancellationRequested)
            {
                return;
            }

            ClaudeSessions.Clear();
            foreach (var session in sessions)
            {
                ClaudeSessions.Add(session);
            }

            var configuredId = ws.ClaudeSessionId.Trim();
            var configuredSession = SessionRows(ws, sessions).FirstOrDefault(
                s => string.Equals(s.Id, configuredId, StringComparison.OrdinalIgnoreCase));
            // 刷新只保留已选 ID，不根据同步目录或“最近会话”猜测用户要恢复谁。
            SelectedClaudeSession = configuredSession;

            if (showError && sessions.Count == 0)
            {
                StatusMessage = "容器内未发现 Claude 历史会话，可手动填写会话 ID";
            }
            else if (showError)
            {
                StatusMessage = $"已发现 {sessions.Count} 个 Claude 历史会话；可选择并确认绑定，同步目录可稍后配置";
            }
        }
        catch (OperationCanceledException)
        {
            // 切换工作区时取消旧查询，不提示过期错误。
        }
        catch (Exception ex)
        {
            if (showError && SelectedWorkspace == ws && _claudeSessionProbeCts == probeCts)
            {
                StatusMessage = $"探测 Claude 会话失败：{ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_claudeSessionProbeCts, probeCts))
            {
                _claudeSessionProbeCts = null;
                IsRefreshingClaudeSessions = false;
            }

            probeCts.Dispose();
        }
    }

    private void RefreshWorkspaceEditors(Workspace? ws)
    {
        LocalPathEditor = ws?.SessionPathsPending == false ? ws.LocalPath : string.Empty;
        RemotePathEditor = ws?.SessionPathsPending == false ? ws.RemotePath : string.Empty;
        RemoteSessionIdEditor = ws?.SessionPathsPending == false ? ws.RemoteSessionId : string.Empty;
        ClaudeSessionIdEditor = ws?.ClaudeSessionId ?? string.Empty;
        RemoteScanRoot = ws is null
            ? string.Empty
            : string.IsNullOrWhiteSpace(ws.RemoteRootPath)
                ? ws.RemotePath
                : ws.RemoteRootPath;

        RemoteSubdirs.Clear();
        SelectedRemoteSubdir = null;
        ClaudeSessions.Clear();
        SelectedClaudeSession = null;
    }

    /// <summary>工作区对象是配置模型，替换集合项以刷新列表中的只读路径和会话显示。</summary>
    private void RefreshWorkspaceItem(Workspace ws)
    {
        var index = Workspaces.IndexOf(ws);
        if (index < 0)
        {
            return;
        }

        // 替换 ItemsSource 中的当前项时，WPF ComboBox 可能先把 SelectedItem 置空，
        // 进而清空同步页编辑框。保存当前选中项，并在同一个保护区内恢复它。
        var keepSelection = SelectedWorkspace?.Id == ws.Id;
        _isRefreshingWorkspaceItem = keepSelection;
        try
        {
            Workspaces[index] = ws;
            if (keepSelection && SelectedWorkspace?.Id != ws.Id)
            {
                SelectedWorkspace = ws;
            }
        }
        finally
        {
            _isRefreshingWorkspaceItem = false;
        }
    }

    // ---------- 远端子目录（对齐原版 remoteProjectDirectories + chooseRemoteDirectory） ----------

    public ObservableCollection<string> RemoteSubdirs { get; } = [];

    [ObservableProperty]
    private string? _selectedRemoteSubdir;

    [ObservableProperty]
    private bool _isScanningRemote;

    partial void OnIsScanningRemoteChanged(bool value) => OnPropertyChanged(nameof(CanScan));

    /// <summary>子目录列表所属的远端根（扫描时的 RemotePath）。</summary>
    [ObservableProperty]
    private string _remoteScanRoot = string.Empty;

    [ObservableProperty]
    private string _newSubdirName = string.Empty;

    [ObservableProperty]
    private bool _isCreatingSubdir;

    partial void OnIsCreatingSubdirChanged(bool value) => OnPropertyChanged(nameof(CanScan));

    [RelayCommand]
    private async Task ScanRemoteSubdirsAsync()
    {
        if (SelectedWorkspace is not { } ws || IsScanningRemote)
        {
            return;
        }

        string scanRoot;
        try
        {
            scanRoot = NormalizeRemotePath(
                string.IsNullOrWhiteSpace(RemoteScanRoot) ? ws.RemotePath : RemoteScanRoot);
        }
        catch (ArgumentException ex)
        {
            StatusMessage = ex.Message;
            return;
        }

        IsScanningRemote = true;
        StatusMessage = "扫描远端子目录…";

        try
        {
            var scanWorkspace = WorkspaceAtPath(ws, scanRoot);
            var dirs = await new RemoteDirectoryBrowser()
                .ListAsync(scanWorkspace).ConfigureAwait(true);

            // 清空/重新填充 ItemsSource 期间，ComboBox 可能自动选中第一项；
            // 该临时选择不能被当作用户选择写回 RemotePath。
            _isRefreshingRemoteSubdirs = true;
            try
            {
                RemoteScanRoot = scanRoot;
                RemoteSubdirs.Clear();
                foreach (var d in dirs)
                {
                    RemoteSubdirs.Add(d);
                }

                SelectedRemoteSubdir = RemoteChildName(scanRoot, ws.RemotePath);
            }
            finally
            {
                _isRefreshingRemoteSubdirs = false;
            }

            if (!string.Equals(ws.RemoteRootPath, scanRoot, StringComparison.Ordinal))
            {
                ws.RemoteRootPath = scanRoot;
                _repo.Upsert(ws);
                RefreshWorkspaceItem(ws);
                OnPropertyChanged(nameof(SelectedWorkspace));
            }

            // 对齐原版语义：列表为空也是有效信息（远端根下没有子目录）
            StatusMessage = dirs.Count == 0
                ? $"{ws.SshHost}:{scanRoot} 下没有子目录"
                : $"找到 {dirs.Count} 个远端子目录";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描失败：{ex.Message}";
        }
        finally
        {
            IsScanningRemote = false;
        }
    }

    [RelayCommand]
    private async Task CreateRemoteSubdirAsync()
    {
        if (SelectedWorkspace is not { } ws || IsCreatingSubdir)
        {
            return;
        }

        var name = NewSubdirName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            StatusMessage = "请输入子目录名";
            return;
        }

        IsCreatingSubdir = true;
        StatusMessage = $"创建远端子目录 {name}…";

        try
        {
            var scanRoot = NormalizeRemotePath(
                string.IsNullOrWhiteSpace(RemoteScanRoot) ? ws.RemotePath : RemoteScanRoot);
            await new RemoteDirectoryBrowser()
                .CreateSubdirAsync(WorkspaceAtPath(ws, scanRoot), name).ConfigureAwait(true);

            // 创建后刷新共享的远端子目录列表，再由选择回调更新 RemotePath。
            NewSubdirName = string.Empty;
            await ScanRemoteSubdirsAsync().ConfigureAwait(true);
            SelectedRemoteSubdir = name;
            StatusMessage = $"已创建 {scanRoot.TrimEnd('/')}/{name}（已设为同步目录）";
        }
        catch (Exception ex)
        {
            StatusMessage = $"创建失败：{ex.Message}";
        }
        finally
        {
            IsCreatingSubdir = false;
        }
    }

    partial void OnSelectedRemoteSubdirChanged(string? value)
    {
        // 对齐原版 selectSyncTarget：remotePath = 根 + "/" + 选中名。
        // 选择具体项目目录后立即保存，保证同步页和工作区页使用同一目标。
        if (!RemoteDirectorySelectionPolicy.ShouldPersistSelection(
                value, _isRefreshingRemoteSubdirs) ||
            SelectedWorkspace is not { } ws || RemoteScanRoot.Length == 0)
        {
            return;
        }

        var fullPath = $"{RemoteScanRoot.TrimEnd('/')}/{value}";
        ws.RemotePath = fullPath;
        ws.RemoteRootPath = RemoteScanRoot;
        ws.ClaudeWorkingDir = string.Empty;
        RemotePathEditor = fullPath;
        _repo.Upsert(ws);
        RefreshWorkspaceItem(ws);
        OnPropertyChanged(nameof(SelectedWorkspace));
        RestoreConnectionCheck();
        ClearPlan();
        StatusMessage = $"远端目录已设为 {ws.RemotePath}，同步页已联动并保存";

        // 目录变化后刷新会话元数据，但不替换用户选择的会话。
        _ = RefreshClaudeSessionsCoreAsync(showError: false);
    }

    private static Workspace WorkspaceAtPath(Workspace source, string remotePath) => new()
    {
        Name = source.Name,
        SshHost = source.SshHost,
        LocalPath = source.LocalPath,
        RemotePath = remotePath,
        RemoteRootPath = remotePath,
    };

    private static string? RemoteChildName(string root, string path)
    {
        var normalizedRoot = root.TrimEnd('/');
        var normalizedPath = path.TrimEnd('/');
        if (!normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
        {
            return null;
        }

        var child = normalizedPath[(normalizedRoot.Length + 1)..];
        return child.Length > 0 && !child.Contains('/', StringComparison.Ordinal) ? child : null;
    }

    // ---------- 工作区 ----------

    public ObservableCollection<Workspace> Workspaces { get; } = [];

    [ObservableProperty]
    private Workspace? _selectedWorkspace;

    partial void OnSelectedWorkspaceChanged(Workspace? value)
    {
        if (_isRefreshingWorkspaceItem)
        {
            return;
        }

        if (value is not null)
        {
            var remembered = value.ClaudeSessionPaths.Count;
            value.RememberClaudeSessionPaths();
            if (value.ClaudeSessionPaths.Count != remembered) { _repo.Upsert(value); }
            _repo.Select(value.Id);
            CurrentMode = value.Options.WorkMode;
        }

        RefreshWorkspaceEditors(value);
        NeedsSessionDirectoryConfirmation = value?.SessionPathsPending == true;
        SessionDirectoryHint = "可直接启动/恢复 Claude，无需设置同步目录；需要同步时再保存目录，已使用过的会话会自动恢复";
        ClearPlan();
        RestoreConnectionCheck();
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanBrowseRemoteDirectory));
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        OnPropertyChanged(nameof(Settings));   // 设置页重新读取新工作区的 Options
        RefreshCommands();

        if (value is not null)
        {
            _ = DetectRemoteRootCoreAsync(
                value, autoUpdateDefault: true, showError: false);

            // 只有 受控主机的 Claude 在受控容器里，切换到其它主机不假设其安装了 Claude。
            if (WorkspacePathMigration.UsesManagedRuntime(value))
            {
                _ = RefreshClaudeSessionsCoreAsync(showError: false);
            }
        }
    }

    [ObservableProperty]
    private WorkMode _currentMode = WorkMode.Realtime;

    partial void OnCurrentModeChanged(WorkMode value)
    {
        if (SelectedWorkspace is { } ws && ws.Options.WorkMode != value)
        {
            ws.Options.WorkMode = value;
            _repo.Upsert(ws);
        }

        OnPropertyChanged(nameof(ModeDescription));
        OnPropertyChanged(nameof(SyncDirectionSummary));
        OnPropertyChanged(nameof(ProtectionHint));
        OnPropertyChanged(nameof(IsManualLike));
    }

    public string ModeDescription => CurrentMode switch
    {
        WorkMode.Realtime => "自动双向同步",
        WorkMode.Manual => "双向安全合并：扫描后手动触发",
        WorkMode.Mirror => "单向镜像：本地内容覆盖到远端",
        _ => "",
    };

    /// <summary>说明当前模式下每个方向的实际含义，避免把双向箭头误解为覆盖方向。</summary>
    public string SyncDirectionSummary => CurrentMode switch
    {
        WorkMode.Realtime =>
            "两端都修改了同一文件时，以较新的版本为准。",
        WorkMode.Manual =>
            "扫描清单中的 → 表示本地传到远端，← 表示远端传到本地；删除按共同基线传播，双端同时修改按最新 mtime 决定；不同文件名按独立路径处理。",
        WorkMode.Mirror =>
            "当前固定为本地 → 远端；本地多出的内容会复制到远端，远端多出的内容可能被删除。",
        _ => "",
    };

    /// <summary>实时模式保护力度弱于手动模式，UI 必须明示。</summary>
    public string ProtectionHint => CurrentMode == WorkMode.Realtime
        ? "按同步记录核实删除，无法确认时标为冲突。"
        : CurrentMode == WorkMode.Manual
            ? "大批删除需要输入目录名确认；不同文件名按独立路径处理，请先核对扫描清单中的方向和删除项"
            : "远端多余内容属于删除项；超过删除保护阈值需要输入目录名确认";

    public bool IsManualLike => CurrentMode != WorkMode.Realtime;

    public bool CanOperate => IsEngineReady && SelectedWorkspace is not null && !IsBusy && !NeedsSessionDirectoryConfirmation;

    /// <summary>首包方向由用户明确选择，不要求 Mutagen 已安装或已启动。</summary>
    public bool CanBootstrap => SelectedWorkspace is not null && !IsBusy && !NeedsSessionDirectoryConfirmation;

    // ---------- 忙碌状态 ----------

    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBrowseRemoteDirectory));
        OnPropertyChanged(nameof(CanSelectClaudeSession));
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanBootstrap));
        OnPropertyChanged(nameof(CanCheckConnection));
        OnPropertyChanged(nameof(CanCreateRemoteDirectory));
        OnPropertyChanged(nameof(CanRefreshClaudeSessions));
        OnPropertyChanged(nameof(CanScan));
        RefreshCommands();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatusMessage))]
    private string _statusMessage = "就绪";

    public string DisplayStatusMessage => IsChecking ? $"正在检查 {SelectedWorkspace?.Name} 的远端连接…" : StatusMessage;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    // ---------- 会话状态 ----------

    public ObservableCollection<WorkspaceSnapshotStatus> SessionStatuses { get; } = [];

    public ObservableCollection<HistoryRowViewModel> HistoryEntries { get; } = [];

    [ObservableProperty]
    private string _engineStatus = "未连接";

    [ObservableProperty]
    private SafetyHalt? _activeHalt;

    [ObservableProperty]
    private HaltDiagnosis? _haltDiagnosis;

    [ObservableProperty]
    private FileDropAlert? _activeDropAlert;

    // ---------- 差异计划 ----------

    public ObservableCollection<ChangeRowViewModel> Changes { get; } = [];

    public ObservableCollection<ConflictRowViewModel> Conflicts { get; } = [];

    [ObservableProperty]
    private SyncPlan? _currentPlan;

    [ObservableProperty]
    private string _planSummary = string.Empty;

    [ObservableProperty]
    private bool _needsDeleteConfirmation;

    [ObservableProperty]
    private string _deleteConfirmationToken = string.Empty;

    [ObservableProperty]
    private string _typedConfirmation = string.Empty;

    public bool HasPlan => CurrentPlan is not null;

    /// <summary>未裁决冲突数，直接由当前冲突行计算，避免显示 0 但仍有未裁决项。</summary>
    public int UnresolvedConflictCount => Conflicts.Count(c => !c.IsResolved);

    public bool CanExecutePlan =>
        CurrentPlan is not null
        && !IsBusy
        && _engineExcludedConflictCount == 0
        && Conflicts.All(c => ConflictResolutionPlanner.IsExecutable(c.Resolution))
        && (!NeedsDeleteConfirmation ||
            string.Equals(TypedConfirmation, DeleteConfirmationToken, StringComparison.Ordinal));

    partial void OnTypedConfirmationChanged(string value) => RefreshCommands();

    // ---------- 命令 ----------

    [RelayCommand]
    private async Task StartMonitoringAsync()
    {
        if (_bridge is null || _monitor is not null)
        {
            return;
        }

        await _bridge.StartDaemonAsync().ConfigureAwait(true);

        _monitor = new SessionMonitor(
            _bridge, _state,
            DeleteGuardPolicy.FromOptions(SelectedWorkspace?.Options ?? new SyncOptions()));

        _monitor.StatusesUpdated += OnStatusesUpdated;
        _monitor.SafetyHaltDetected += OnHaltDetected;
        _monitor.FileDropDetected += OnFileDropDetected;
        _monitor.EngineError += OnEngineError;

        _monitor.Start();
        EngineStatus = "监控中";
    }

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (SelectedWorkspace is not { } ws || !CanScan)
        {
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = CurrentMode == WorkMode.Realtime
            ? "实时模式：读取本地与远端清单，生成精确差异…"
            : "扫描两端：本地与远端 SSH 同时开始…";
        ClearPlan();

        _opCts?.Dispose();
        var operationCts = new CancellationTokenSource();
        _opCts = operationCts;
        Task<LocalScanResult>? localTask = null;
        Task<RemoteScanResult>? remoteTask = null;

        // 先取基线，再开始两端枚举：内容校验可以复用仍与基线一致的哈希，
        // 避免为未变化文件重复读取内容。
        var baselineInfo = _state.GetLatestSnapshot(ws.Id);
        var baseline = baselineInfo is null
            ? DiffScanner.NoBaseline
            : _state.LoadSnapshotEntries(baselineInfo.Id)
                .ToDictionary(e => e.Path, e => e, StringComparer.Ordinal);
        var localFingerprints = _state.LoadEndpointFingerprints(ws.Id, Endpoint.Local);
        var remoteFingerprints = _state.LoadEndpointFingerprints(ws.Id, Endpoint.Remote);

        try
        {
            // 工作区可以切换远端项目；旧 Mutagen 会话若仍绑定旧端点，
            // 后面的 flush 只会同步旧目录，导致当前扫描差异执行后反复出现。
            if (_bridge is not null)
            {
                try
                {
                    await ReconcileMutagenSessionAsync(ws, CurrentMode, operationCts.Token)
                        .ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 独立的本地/远端清单仍可用于诊断；执行时会再次严格校验。
                    StatusMessage += $"；同步会话路径校验失败：{ex.Message}";
                }
            }

            localTask = Task.Run(
                () => new LocalScanner().Scan(
                    ws.LocalPath,
                    ws.ExcludeRules,
                    ct: operationCts.Token,
                    progress: p => ReportScanProgress(
                        operationCts, $"本地扫描中：已读取 {p.EntryCount} 项…"),
                    includeGitMetadata: false),
                operationCts.Token);

            LocalScanResult localResult;
            RemoteScanResult remoteResult;

            if (CurrentMode == WorkMode.Realtime)
            {
                localResult = await localTask.ConfigureAwait(true);
                ReportScanProgress(
                    operationCts,
                    $"本地扫描完成：{localResult.FileCount} 个文件 / {localResult.DirCount} 个目录；正在读取远端清单…");

                // 文件数和总字节数相同也可能是不同路径（例如 v23 与 v32），
                // 不能据此跳过远端清单，否则无法保证双端真正对齐。
                ReportScanProgress(operationCts, "执行一次受控的远端 SSH 清单扫描…");
                remoteTask = new RemoteScanner().ScanAsync(
                    ws.SshHost,
                    ws.RemotePath,
                    ws.ExcludeRules,
                    sshPath: _sshEnv.SshPath,
                    ct: operationCts.Token,
                    progress: p => ReportScanProgress(
                        operationCts, $"远端扫描中：已读取 {p.EntryCount} 项…"),
                    includeGitMetadata: false);
                remoteResult = await remoteTask.ConfigureAwait(true);
                ReportScanProgress(
                    operationCts,
                    $"远端扫描完成：{remoteResult.FileCount} 个文件 / {remoteResult.DirCount} 个目录；生成差异…");
            }
            else
            {
                remoteTask = new RemoteScanner().ScanAsync(
                    ws.SshHost,
                    ws.RemotePath,
                    ws.ExcludeRules,
                    sshPath: _sshEnv.SshPath,
                    ct: operationCts.Token,
                    progress: p => ReportScanProgress(
                        operationCts, $"远端扫描中：已读取 {p.EntryCount} 项…"),
                    includeGitMetadata: false);

                LocalScanResult? local = null;
                RemoteScanResult? remote = null;
                var pending = new HashSet<Task> { localTask, remoteTask };

                while (pending.Count > 0)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(true);
                    pending.Remove(completed);

                    if (ReferenceEquals(completed, localTask))
                    {
                        local = await localTask.ConfigureAwait(true);
                        ReportScanProgress(
                            operationCts,
                            $"本地扫描完成：{local.FileCount} 个文件 / {local.DirCount} 个目录；等待远端…");
                    }
                    else
                    {
                        remote = await remoteTask.ConfigureAwait(true);
                        ReportScanProgress(
                            operationCts,
                            $"远端扫描完成：{remote.FileCount} 个文件 / {remote.DirCount} 个目录；等待本地…");
                    }
                }

                localResult = local!;
                remoteResult = remote!;
            }

            // 基线和两端指纹缓存中已经保存的哈希可以直接复用；只有
            // 没有可确认内容身份的同路径文件才需要再读取两端内容。
            ContentHashCoordinator.ReuseKnownHashes(baseline, localResult.Entries);
            ContentHashCoordinator.ReuseKnownHashes(localFingerprints, localResult.Entries);
            ContentHashCoordinator.ReuseKnownHashes(baseline, remoteResult.Entries);
            ContentHashCoordinator.ReuseKnownHashes(remoteFingerprints, remoteResult.Entries);

            var hashPaths = ContentHashCoordinator.SelectPaths(
                baseline, localResult.Entries, remoteResult.Entries, ws.Options);
            var hashFailures = 0;
            if (hashPaths.Count > 0)
            {
                ReportScanProgress(
                    operationCts,
                    $"正在校验 {hashPaths.Count} 个同路径文件内容（顺序读取，避免占满远端）…");

                // 本地和远端内容校验不并发，避免扫描大仓库时同时压满
                // 本地磁盘和远端容器 CPU；指纹缓存会让后续扫描跳过已验证文件。
                var localHashes = await Task.Run(
                    () => LocalScanner.HashEntries(
                        ws.LocalPath,
                        localResult.Entries,
                        hashPaths,
                        operationCts.Token,
                        p => ReportScanProgress(
                            operationCts, $"本地内容校验中：已完成 {p.EntryCount} 项…")),
                    operationCts.Token).ConfigureAwait(true);
                var remoteHashes = await new RemoteScanner().HashAsync(
                    ws.SshHost,
                    ws.RemotePath,
                    hashPaths,
                    sshPath: _sshEnv.SshPath,
                    ct: operationCts.Token,
                    progress: p => ReportScanProgress(
                        operationCts, $"远端内容校验中：已完成 {p.EntryCount} 项…"))
                    .ConfigureAwait(true);
                ContentHashCoordinator.ApplyHashes(localResult.Entries, localHashes.Hashes);
                ContentHashCoordinator.ApplyHashes(remoteResult.Entries, remoteHashes.Hashes);
                hashFailures = localHashes.FailedPaths.Count + remoteHashes.FailedPaths.Count;
            }

            var scanner = new DiffScanner(ws.Options);

            var plan = CurrentMode == WorkMode.Mirror
                ? scanner.PlanMirror(
                    localResult.Entries, remoteResult.Entries,
                    ChangeFlow.LocalToRemote, ws.Name, ws.LocalPath, ws.RemotePath)
                : scanner.PlanMerge(
                    baseline, localResult.Entries, remoteResult.Entries,
                    ws.Name, ws.LocalPath, ws.RemotePath);

            string? engineConflictWarning = null;
            _engineExcludedConflictCount = 0;
            if (_bridge is not null)
            {
                try
                {
                    // 读取的是本机 Mutagen 守护进程状态，不会再次扫描远端文件。
                    var sessions = await _bridge
                        .ListForPairAsync(ws, operationCts.Token)
                        .ConfigureAwait(true);
                    _engineExcludedConflictCount = sessions
                        .Aggregate(0UL, (total, session) =>
                            total + session.ExcludedConflicts);
                    plan = MutagenConflictProjector.MergeIntoPlan(
                        plan,
                        sessions.SelectMany(session => session.Conflicts ?? []),
                        localResult.Entries,
                        remoteResult.Entries);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 独立清单仍可用于诊断；但不能假装已经读取到引擎冲突状态。
                    engineConflictWarning = $"无法读取同步引擎冲突状态：{ex.Message}";
                }
            }

            ApplyPlan(plan, ws, remoteResult.FileCount, localResult, baselineInfo is null);
            SaveEndpointFingerprints(localResult.Entries, remoteResult.Entries, ws);
            if (_engineExcludedConflictCount > 0)
            {
                StatusMessage +=
                    $"；同步引擎还有 {_engineExcludedConflictCount} 个未展开冲突，暂不能执行";
            }

            if (engineConflictWarning is not null)
            {
                StatusMessage += $"；{engineConflictWarning}";
            }

            if (hashFailures > 0)
            {
                StatusMessage += $"；{hashFailures} 个文件未能完成内容校验，已按保守方式保留在差异中";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描已取消";
        }
        catch (Exception ex)
        {
            operationCts.Cancel();
            StatusMessage = $"扫描失败：{ex.Message}";
        }
        finally
        {
            operationCts.Cancel();
            if (localTask is not null || remoteTask is not null)
            {
                try
                {
                    var scanTasks = new List<Task>();
                    if (localTask is not null)
                    {
                        scanTasks.Add(localTask);
                    }

                    if (remoteTask is not null)
                    {
                        scanTasks.Add(remoteTask);
                    }

                    await Task.WhenAll(scanTasks).ConfigureAwait(true);
                }
                catch
                {
                    // 主异常已经在上方展示；这里只负责观察并收尾另一端任务。
                }
            }

            if (ReferenceEquals(_opCts, operationCts))
            {
                _opCts = null;
            }

            operationCts.Dispose();
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    private void ReportScanProgress(CancellationTokenSource operationCts, string message)
    {
        RunOnUi(() =>
        {
            if (ReferenceEquals(_opCts, operationCts) &&
                !operationCts.IsCancellationRequested &&
                IsBusy)
            {
                StatusMessage = message;
            }
        });
    }

    private void ApplyPlan(
        SyncPlan plan, Workspace ws, int remoteFileCount,
        LocalScanResult local, bool baselineMissing)
    {
        CurrentPlan = plan;

        Changes.Clear();
        foreach (var c in ExecutionOrder.Sort(plan.Changes))
        {
            Changes.Add(new ChangeRowViewModel(c));
        }

        Conflicts.Clear();
        foreach (var cf in plan.Conflicts)
        {
            var row = new ConflictRowViewModel(cf);
            row.PropertyChanged += OnConflictRowPropertyChanged;
            Conflicts.Add(row);
        }

        // 敏感文件检查
        var sensitiveHits = SensitiveGuard.FindHits(
            plan.Changes.Select(c => c.Path),
            ws.SensitivePatterns,
            ws.SensitiveAllowlist);

        // 删除保护
        var report = DeleteGuard.Evaluate(
            plan.Changes, remoteFileCount,
            DeleteGuardPolicy.FromOptions(ws.Options),
            sensitiveHits);

        NeedsDeleteConfirmation = report.Level == SafetyLevel.NeedsConfirmation;
        DeleteConfirmationToken = NeedsDeleteConfirmation
            ? IOPath.GetFileName(ws.RemotePath.TrimEnd('/'))
            : string.Empty;
        TypedConfirmation = string.Empty;

        var parts = new List<string>
        {
            $"新增 {plan.AddCount}",
            $"修改 {plan.ModifyCount}",
            $"删除 {plan.DeleteCount}",
        };

        if (plan.Conflicts.Count > 0)
        {
            parts.Add($"冲突 {plan.Conflicts.Count}");
        }

        if (sensitiveHits.Count > 0)
        {
            parts.Add($"敏感 {sensitiveHits.Count}");
        }

        parts.Add(ChangeRowViewModel.FormatBytes(plan.TotalBytes));

        PlanSummary = string.Join("　", parts);

        var notes = new List<string>();
        if (baselineMissing)
        {
            notes.Add("无历史基线，本次按双方比较（两端都有的文件会被判为冲突）");

            if (CurrentMode == WorkMode.Realtime)
            {
                notes.Add("实时首次同步采用双向安全合并：本地独有项推到远端，远端独有项拉到本地");
            }
        }

        if (report.BaselineSuspect)
        {
            notes.Add("变更量异常大，疑似目录被重建 —— 请确认后再执行");
        }

        if (local.Invalid.Count > 0)
        {
            notes.Add($"{local.Invalid.Count} 个本地路径非法，已跳过");
        }

        if (local.Skipped.Count > 0)
        {
            notes.Add($"{local.Skipped.Count} 个本地文件被占用或无权限");
        }

        StatusMessage = notes.Count > 0
            ? string.Join("；", notes)
            : $"扫描完成，共 {plan.Changes.Count + plan.Conflicts.Count} 项变更";

        OnPropertyChanged(nameof(HasPlan));
        RefreshConflictCount();
        RefreshCommands();
    }

    [RelayCommand]
    private async Task ExecuteAsync()
    {
        if (SelectedWorkspace is not { } ws || _bridge is null || !CanExecutePlan)
        {
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "执行同步…";

        var pausedForDelete = false;
        var pausedForGit = false;
        var sessionName = MutagenBridge.SessionName(ws);
        string? gitHistoryMessage = null;
        try
        {
            var sessions = await ReconcileMutagenSessionAsync(ws, CurrentMode).ConfigureAwait(true);
            if (sessions.Count > 0) sessionName = MutagenBridge.SessionTarget(sessions[0]);

            // 暂停会话保留的是上次错误；重试以本次本地访问检查及恢复后的校验为准。
            SyncAccessGuard.ThrowIfEndpointProblems(sessions.Where(s => !s.Paused));
            var preflightChanges = Changes.Where(row => row.IsSelected).Select(row => row.Change)
                .Concat(ConflictResolutionPlanner.BuildChanges(Conflicts.Select(row => row.Item))).ToList();
            StatusMessage = "检查文件占用与访问权限…";
            await Task.Run(() => SyncAccessGuard.EnsureLocalAccess(ws, preflightChanges)).ConfigureAwait(true);

            // Git 历史交接可能切换工作树或更新工作树。实时会话必须先暂停，
            // 否则 Mutagen 与 git checkout/merge 会同时写同一批普通文件。
            if (CurrentMode == WorkMode.Realtime && sessions.Count > 0)
            {
                var session = sessions.FirstOrDefault(s =>
                    string.Equals(s.Name, sessionName, StringComparison.Ordinal))
                    ?? sessions[0];
                if (!session.Paused && !session.IsHalted)
                {
                    var pause = await _bridge
                        .PauseAsync(sessionName)
                        .ConfigureAwait(true);
                    if (!pause.Success)
                    {
                        throw new ProcessException($"暂停同步会话失败：{pause.Combined}", pause);
                    }

                    pausedForGit = true;
                }
            }

            StatusMessage = "交接 Git 历史…";
            var gitHistory = await new GitHistoryBridge()
                .ReconcileAsync(ws)
                .ConfigureAwait(true);
            if (!gitHistory.Success)
            {
                throw new InvalidOperationException(gitHistory.Message);
            }

            if (gitHistory.Changed)
            {
                gitHistoryMessage = gitHistory.Message;
                StatusMessage = gitHistory.Message;
            }

            var selectedChanges = Changes
                .Where(row => row.IsSelected &&
                              !row.Change.IsExcluded)
                .Select(row => row.Change)
                .ToList();
            var conflictChanges = ConflictResolutionPlanner.BuildChanges(
                Conflicts.Select(row => row.Item));
            var executionChanges = MutagenConflictProjector.PrepareForExecution(
                selectedChanges.Concat(conflictChanges), sessions);
            var hasDeletionPreparation = executionChanges.Any(c =>
                c.Kind == ChangeKind.Delete || c.RequiresTargetReset);

            // 实时会话可能在扫描完成后自行把删除项推回去；
            // 先暂停，落实计划中的删除/目标替换，再恢复并 flush。
            if (hasDeletionPreparation &&
                CurrentMode == WorkMode.Realtime &&
                sessions.Count > 0 &&
                !pausedForGit)
            {
                var session = sessions.FirstOrDefault(s =>
                    string.Equals(s.Name, sessionName, StringComparison.Ordinal))
                    ?? sessions[0];

                if (!session.Paused && !session.IsHalted)
                {
                    var pause = await _bridge
                        .PauseAsync(sessionName)
                        .ConfigureAwait(true);
                    if (!pause.Success)
                    {
                        throw new ProcessException($"暂停同步会话失败：{pause.Combined}", pause);
                    }

                    pausedForDelete = true;
                }
            }

            if (hasDeletionPreparation)
            {
                var deleted = await new SyncDeletionExecutor()
                    .ApplyAsync(
                        ws,
                        CurrentPlan!.Id,
                        executionChanges,
                        _state,
                        _sshEnv.SshPath)
                    .ConfigureAwait(true);

                if (deleted > 0)
                {
                    StatusMessage = $"已完成 {deleted} 项删除或旧版本替换准备，继续同步…";
                }
            }

            if (pausedForDelete || pausedForGit || sessions.Any(s => s.Paused))
            {
                var resume = await _bridge
                    .ResumeAsync(sessionName)
                    .ConfigureAwait(true);
                if (!resume.Success)
                {
                    throw new ProcessException($"恢复同步会话失败：{resume.Combined}", resume);
                }

                pausedForDelete = false;
                pausedForGit = false;
            }

            if (sessions.Count == 0)
            {
                var createdSession = await _bridge
                    .CreateAsync(ws, CurrentMode)
                    .ConfigureAwait(true);

                // 显式执行必须等待一次成功周期，才能把当前结果写成共同基线。
                var firstFlush = await _bridge
                    .FlushAsync(createdSession)
                    .ConfigureAwait(true);
                if (!firstFlush.Success)
                {
                    throw new ProcessException(
                        $"首次同步失败：{firstFlush.Combined}", firstFlush);
                }

                await VerifySyncSessionAsync(ws, createdSession).ConfigureAwait(true);

                StatusMessage = "会话已创建，首次同步完成";
            }
            else
            {
                var result = await _bridge.FlushAsync(sessionName).ConfigureAwait(true);
                if (!result.Success)
                {
                    throw new ProcessException($"同步失败：{result.Combined}", result);
                }

                await VerifySyncSessionAsync(ws, sessionName).ConfigureAwait(true);

                StatusMessage = "同步完成";
            }

            // flush 只代表引擎接受了命令；只有两端复扫、内容校验和 Git
            // 历史都通过，才允许把这一刻写成新的共同基线。
            var verification = await VerifyAndUpdateBaselineAfterSyncAsync(ws, executionChanges)
                .ConfigureAwait(true);
            StatusMessage = verification.Message;

            _state.AppendHistory(
                ws.Id,
                CurrentMode.ToString(),
                "OK",
                $"{PlanSummary}；{verification.Details}");

            if (gitHistoryMessage is not null)
            {
                StatusMessage += $"；{gitHistoryMessage}";
            }

            LoadHistoryRows();
            ClearPlan();
        }
        catch (Exception ex)
        {
            StatusMessage = $"执行失败：{ex.Message}";
            // 失败可能发生在部分传输之后，旧计划不能再作为执行依据。
            ClearPlan();
            try
            {
                var remainingSessions = await _bridge.ListForPairAsync(ws).ConfigureAwait(true);
                if (remainingSessions.Count > 0)
                {
                    var pause = await _bridge.PauseAsync(MutagenBridge.SessionTarget(remainingSessions[0])).ConfigureAwait(true);
                    StatusMessage += pause.Success ? "；同步已暂停" : $"；暂停失败：{pause.Combined}";
                }
            }
            catch (Exception pauseError) { StatusMessage += $"；暂停失败：{pauseError.Message}"; }
            pausedForDelete = false;
            pausedForGit = false;
            StatusMessage += "；请关闭占用文件或处理错误后重新扫描差异，再执行";
            _state.AppendHistory(ws.Id, CurrentMode.ToString(), "Failed", ex.Message);
            LoadHistoryRows();
            MessageBox.Show(StatusMessage, "同步未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (pausedForDelete || pausedForGit)
            {
                try
                {
                    var resume = await _bridge
                        .ResumeAsync(sessionName)
                        .ConfigureAwait(true);
                    if (!resume.Success)
                    {
                        StatusMessage += "；同步会话仍处于暂停状态，请重新检查连接";
                    }
                }
                catch (Exception ex)
                {
                    StatusMessage += $"；恢复同步会话失败：{ex.Message}";
                }
            }

            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>
    /// 返回当前工作区可复用的 Mutagen 会话。
    /// 其他目录对保持后台运行，只检查当前目录对的配置。
    /// </summary>
    private async Task<List<MutagenSession>> ReconcileMutagenSessionAsync(
        Workspace ws,
        WorkMode mode,
        CancellationToken ct = default)
    {
        if (_bridge is null)
        {
            return [];
        }

        return await _bridge.ReconcilePairAsync(ws, mode, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// flush 成功只代表命令本身成功，不能代表会话已经没有冲突或问题。
    /// 在写共同基线前重新读取会话状态，给实时会话一个短暂的收敛窗口。
    /// </summary>
    private async Task VerifySyncSessionAsync(Workspace ws, string sessionName)
    {
        const int attempts = 20;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string lastIssue = "同步会话状态尚未收敛";

        try
        {
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var sessions = await _bridge!
                    .ListForPairAsync(ws, timeout.Token)
                    .ConfigureAwait(true);
                var session = sessions.FirstOrDefault(item =>
                    string.Equals(MutagenBridge.SessionTarget(item), sessionName, StringComparison.Ordinal));

                if (session is null)
                {
                    lastIssue = "同步会话不存在，未写入共同基线";
                }
                else
                {
                    SyncAccessGuard.ThrowIfEndpointProblems([session]);
                    var issues = new List<string>();
                    if (session.Paused)
                    {
                        issues.Add("会话仍处于暂停状态");
                    }

                    if (session.HasConflicts)
                    {
                        issues.Add($"仍有 {session.ConflictCount} 项冲突");
                        var paths = session.Conflicts?
                            .Select(conflict => conflict.Root)
                            .Where(path => !string.IsNullOrWhiteSpace(path))
                            .Take(10).ToList();
                        if (paths is { Count: > 0 })
                        {
                            issues.Add("冲突路径：" + string.Join("、", paths));
                        }
                    }

                    if (session.IsHalted)
                    {
                        issues.Add($"会话已暂停：{session.LastError}");
                    }

                    if (issues.Count == 0)
                    {
                        return;
                    }

                    lastIssue = string.Join("；", issues);
                }

                if (attempt + 1 < attempts)
                {
                    await Task.Delay(500, timeout.Token).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException("同步状态校验超时，未写入共同基线");
        }

        throw new InvalidOperationException($"同步未完成：{lastIssue}");
    }

    /// <summary>
    /// 同步后的事务收口：复扫两端、按需校验内容、复核 Git 历史，全部通过后
    /// 才写共同基线。任一项失败都不覆盖旧基线，并作废旧计划。
    /// </summary>
    private async Task<SyncVerificationOutcome> VerifyAndUpdateBaselineAfterSyncAsync(
        Workspace ws, IReadOnlyList<FileChange> expectedChanges)
    {
        StatusMessage = "同步完成，复扫两端目录…";
        var previousSnapshot = _state.GetLatestSnapshot(ws.Id);
        var baseline = previousSnapshot is null
            ? DiffScanner.NoBaseline
            : _state.LoadSnapshotEntries(previousSnapshot.Id)
                .ToDictionary(e => e.Path, e => e, StringComparer.Ordinal);
        var localFingerprints = _state.LoadEndpointFingerprints(ws.Id, Endpoint.Local);
        var remoteFingerprints = _state.LoadEndpointFingerprints(ws.Id, Endpoint.Remote);

        var local = await Task.Run(
            () => new LocalScanner().Scan(
                ws.LocalPath,
                ws.ExcludeRules,
                ct: CancellationToken.None,
                includeGitMetadata: false),
            CancellationToken.None).ConfigureAwait(true);
        ValidatePostSyncLocalScan(local);

        var remote = await new RemoteScanner().ScanAsync(
            ws.SshHost,
            ws.RemotePath,
            ws.ExcludeRules,
            sshPath: _sshEnv.SshPath,
            ct: CancellationToken.None,
            includeGitMetadata: false).ConfigureAwait(true);
        if (!remote.RootExists)
        {
            throw new InvalidOperationException("远端同步目录不存在");
        }

        EndpointAlignmentVerifier.EnsureExpectedTransfersExist(expectedChanges, local.Entries, remote.Entries);
        ContentHashCoordinator.ReuseKnownHashes(baseline, local.Entries);
        ContentHashCoordinator.ReuseKnownHashes(localFingerprints, local.Entries);
        ContentHashCoordinator.ReuseKnownHashes(baseline, remote.Entries);
        ContentHashCoordinator.ReuseKnownHashes(remoteFingerprints, remote.Entries);

        var hashPaths = ContentHashCoordinator.SelectPaths(
            baseline, local.Entries, remote.Entries, ws.Options);
        var hashFailures = 0;
        if (hashPaths.Count > 0)
        {
            StatusMessage = $"同步后校验 {hashPaths.Count} 个文件内容…";

            // 两端顺序读取，避免验证阶段再次同时占用本地磁盘和远端 CPU。
            var localHashes = await Task.Run(
                () => LocalScanner.HashEntries(
                    ws.LocalPath,
                    local.Entries,
                    hashPaths,
                    progress: p =>
                    {
                        if (p.EntryCount == 1 || p.EntryCount % 100 == 0)
                        {
                            RunOnUi(() => StatusMessage =
                                $"同步后校验本地内容：已完成 {p.EntryCount}/{hashPaths.Count} 项…");
                        }
                    }),
                CancellationToken.None).ConfigureAwait(true);
            ContentHashCoordinator.ApplyHashes(local.Entries, localHashes.Hashes);

            var remoteHashes = await new RemoteScanner().HashAsync(
                ws.SshHost,
                ws.RemotePath,
                hashPaths,
                sshPath: _sshEnv.SshPath,
                ct: CancellationToken.None,
                progress: p =>
                {
                    if (p.EntryCount == 1 || p.EntryCount % 100 == 0)
                    {
                        RunOnUi(() => StatusMessage =
                            $"同步后校验远端内容：已完成 {p.EntryCount}/{hashPaths.Count} 项…");
                    }
                }).ConfigureAwait(true);
            ContentHashCoordinator.ApplyHashes(remote.Entries, remoteHashes.Hashes);
            hashFailures = localHashes.FailedPaths.Count + remoteHashes.FailedPaths.Count;
        }

        SaveEndpointFingerprints(local.Entries, remote.Entries, ws);

        var alignment = EndpointAlignmentVerifier.Compare(
            local.Entries,
            remote.Entries,
            requireContentHash: ws.Options.Checksum != ChecksumPolicy.SizeAndTime);
        if (!alignment.IsAligned)
        {
            // 生成残留诊断，但失败出口会作废计划，重试前必须重新扫描。
            var residualPlan = new DiffScanner(ws.Options).PlanMerge(
                baseline,
                local.Entries,
                remote.Entries,
                ws.Name,
                ws.LocalPath,
                ws.RemotePath);
            ApplyPlan(residualPlan, ws, remote.FileCount, local, baseline.Count == 0);

            var detail = alignment.Describe();
            if (hashFailures > 0)
            {
                detail += $"；另有 {hashFailures} 个文件内容读取失败";
            }

            throw new InvalidOperationException(detail);
        }

        var gitProbe = await new GitHistoryBridge()
            .InspectAsync(ws)
            .ConfigureAwait(true);
        EnsureGitHistoryAligned(gitProbe);

        _state.CreateSnapshot(
            ws.Id,
            local.Entries.Values.ToList(),
            purpose: "baseline",
            mode: CurrentMode.ToString().ToLowerInvariant(),
            direction: "merge",
            engine: "mutagen",
            status: "success",
            note: "after-sync/verified");
        _state.PruneSnapshots(ws.Id);

        return new SyncVerificationOutcome(
            $"同步完成且复核通过：两端 {local.FileCount} 个文件 / " +
            $"{ChangeRowViewModel.FormatBytes(local.TotalBytes)} 已对齐",
            $"复扫两端通过；内容身份确认 {local.FileCount} 项，本次读取 " +
            $"{hashPaths.Count} 项；Git 历史已对齐");
    }

    private static void ValidatePostSyncLocalScan(LocalScanResult local)
    {
        if (!local.RootExists)
        {
            throw new InvalidOperationException("本地同步目录不存在");
        }

        if (local.Skipped.Count > 0)
        {
            throw new InvalidOperationException(
                $"本地有 {local.Skipped.Count} 个文件被占用或无权限");
        }

        if (local.Invalid.Count > 0)
        {
            throw new InvalidOperationException(
                $"本地有 {local.Invalid.Count} 个非法路径");
        }
    }

    private static void EnsureGitHistoryAligned(GitHistoryProbeResult probe)
    {
        if (probe.Local.IsRepository != probe.Remote.IsRepository)
        {
            throw new InvalidOperationException(
                "同步后 Git 历史未对齐：只有一端存在 .git 工作树仓库");
        }

        if (!probe.Local.IsRepository)
        {
            return;
        }

        if (probe.Local.HasHead != probe.Remote.HasHead ||
            (probe.Local.HasHead &&
             (!string.Equals(probe.Local.Head, probe.Remote.Head,
                 StringComparison.OrdinalIgnoreCase) ||
              !string.Equals(probe.Local.Branch, probe.Remote.Branch,
                  StringComparison.Ordinal))))
        {
            throw new InvalidOperationException(
                $"同步后 Git 历史仍未对齐：本地 {probe.Local.Branch}@{ShortGit(probe.Local.Head)}，" +
                $"远端 {probe.Remote.Branch}@{ShortGit(probe.Remote.Head)}；未写入共同基线");
        }
    }

    private static string ShortGit(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? "无提交"
            : value.Length <= 12 ? value : value[..12];

    private void SaveEndpointFingerprints(
        IReadOnlyDictionary<string, Entry> local,
        IReadOnlyDictionary<string, Entry> remote,
        Workspace ws)
    {
        try
        {
            _state.SaveEndpointFingerprints(ws.Id, Endpoint.Local, local);
            _state.SaveEndpointFingerprints(ws.Id, Endpoint.Remote, remote);
        }
        catch (Exception ex)
        {
            // 指纹缓存只是性能优化，不能让已经完成的差异扫描失败。
            StatusMessage += $"；指纹缓存未更新：{ex.Message}";
        }
    }

    private sealed record SyncVerificationOutcome(string Message, string Details);

    [RelayCommand(CanExecute = nameof(CanBootstrap))]
    private async Task BootstrapAsync()
    {
        if (SelectedWorkspace is not { } ws || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "首包下载…";

        var progress = new Progress<BootstrapProgress>(p =>
        {
            IsProgressIndeterminate = p.Phase == BootstrapPhase.Packing ||
                                      (p.Phase == BootstrapPhase.Transferring && p.TotalBytes <= 0);
            ProgressValue = p.OverallFraction * 100;
            StatusMessage = $"{p.Phase}：{p.Message}";
        });

        try
        {
            var result = await new BootstrapService()
                .PullAsync(ws, progress, _state).ConfigureAwait(true);

            if (result.Success)
            {
                StatusMessage =
                    $"首包完成：普通文件 {result.FileCount} 个 / " +
                    $"{ChangeRowViewModel.FormatBytes(result.TotalBytes)} / " +
                    $"{result.Elapsed.TotalSeconds:N1}s" +
                    (result.GitHistoryIncluded ? "；Git 完整历史已核验" : "");

                if (result.Warnings is { Count: > 0 })
                {
                    StatusMessage += $"（{result.Warnings.Count} 条告警）";
                    foreach (var w in result.Warnings)
                    {
                        _state.AppendHistory(ws.Id, "Bootstrap", "Warning", w);
                    }
                }

                _state.AppendHistory(ws.Id, "Bootstrap", "OK", StatusMessage +
                    (result.DiagnosticLogPath is null ? "" : $"\n诊断日志：{result.DiagnosticLogPath}"));
            }
            else
            {
                StatusMessage = $"首包失败：{result.Error}";
                _state.AppendHistory(ws.Id, "Bootstrap", "Failed", result.Error +
                    (result.DiagnosticLogPath is null ? "" : $"\n诊断日志：{result.DiagnosticLogPath}"));
            }
        }
        catch (BootstrapException ex)
        {
            StatusMessage = $"[{ex.Code}] {ex.Message}";
            _state.AppendHistory(ws.Id, "Bootstrap", "Failed", ex.Message);
        }
        catch (Exception ex)
        {
            StatusMessage = $"首包失败：{ex.Message}";
        }
        finally
        {
            LoadHistoryRows();
            IsBusy = false;
            IsProgressIndeterminate = false;
            ProgressValue = 0;
        }
    }

    /// <summary>
    /// 对齐原版 runClaude(workspace)：先 select 切换当前工作区，再打开 Claude。
    /// 参数为 null 时用当前选中（托盘按钮场景）。
    /// </summary>
    [RelayCommand]
    private async Task OpenClaudeAsync(Workspace? workspace = null)
    {
        var ws = workspace ?? SelectedWorkspace;
        if (ws is null)
        {
            return;
        }

        // 原版语义：从工作区列表启动时先切换当前工作区
        if (workspace is not null && SelectedWorkspace?.Id != workspace.Id)
        {
            SelectedWorkspace = workspace;
        }

        var sessionId = ws.ClaudeSessionId.Trim();
        // 启动只读取会话选择；未保存的同步路径不参与校验或持久化。
        var selectedSession = SessionRows(ws, ClaudeSessions).FirstOrDefault(session =>
            string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase));
        var launchWorkspace = TtmuxLauncher.PrepareClaudeLaunch(ws, sessionId, selectedSession);
        var sessionTopic = selectedSession?.TitleText;
        StatusMessage = "正在打开 ttmux 并核验远端连接…";

        var result = await new TtmuxLauncher(TtmuxPath)
            .OpenClaudeAsync(
                launchWorkspace,
                sessionTopic: sessionTopic,
                localCwd: launchWorkspace.LocalPath).ConfigureAwait(true);

        if (SelectedWorkspace?.Id == ws.Id && string.Equals(ws.ClaudeSessionId.Trim(), sessionId, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = result.Success
                ? result.Message ?? $"已在 ttmux 打开 {result.WorkspaceName}"
                : result.Unconfirmed ? result.Message! : $"启动失败：{result.Message}";
            if (result.Success && sessionId.Length == 0)
            {
                StatusMessage += "；新会话生成历史记录后，可点击“刷新会话”选择；同步目录不会自动绑定";
            }
        }

        _state.AppendHistory(
            ws.Id, "OpenClaude", result.Success ? "OK" : result.Unconfirmed ? "Unconfirmed" : "Failed", result.Message);
        LoadHistoryRows();
    }

    [RelayCommand]
    private void OpenLocalFolder()
    {
        if (SelectedWorkspace is { } ws)
        {
            new TtmuxLauncher(TtmuxPath).OpenLocalDirectory(ws);
        }
    }

    [RelayCommand]
    private async Task ResolveHaltAsync(HaltResolution resolution)
    {
        if (ActiveHalt is not { } halt || _safety is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var ok = await _safety
                .ResolveAsync(halt.WorkspaceId, halt.SessionName, resolution)
                .ConfigureAwait(true);

            StatusMessage = ok ? "已处理" : "处理失败，请查看历史";

            if (ok)
            {
                ActiveHalt = null;
                HaltDiagnosis = null;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void DismissDropAlert() => ActiveDropAlert = null;

    [RelayCommand]
    private void SelectAllChanges()
    {
        foreach (var c in Changes)
        {
            c.IsSelected = true;
        }
    }

    [RelayCommand]
    private void DeselectAllChanges()
    {
        foreach (var c in Changes)
        {
            c.IsSelected = false;
        }
    }

    [RelayCommand]
    private void ResolveAllConflicts(ConflictResolution resolution)
    {
        foreach (var c in Conflicts)
        {
            c.Resolution = resolution;
        }

        RefreshConflictCount();
        RefreshCommands();
    }

    private void OnConflictRowPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConflictRowViewModel.IsResolved) or
            nameof(ConflictRowViewModel.Resolution))
        {
            RefreshConflictCount();
            RefreshCommands();
        }
    }

    /// <summary>
    /// 以本地同步目录初始化远端目录，供 Claude 在远端继续工作。
    /// 这是显式全量上传，不会自动由实时同步触发。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanBootstrap))]
    private async Task BootstrapUploadAsync()
    {
        if (SelectedWorkspace is not { } ws || IsBusy)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            $"将把本地同步目录的全部内容上传到远端，并覆盖远端同路径文件。\n\n" +
            $"本地：{ws.LocalPath}\n" +
            $"远端：{ws.SshHost}:{ws.RemotePath}\n\n" +
            "远端独有的普通文件也会先移入回收站；.git 历史不会按文件删除。是否继续？",
            "确认首包上传",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "首包上传…";

        var progress = new Progress<BootstrapProgress>(p =>
        {
            IsProgressIndeterminate = false;
            ProgressValue = p.OverallFraction * 100;
            StatusMessage = $"{p.Phase}：{p.Message}";
        });

        try
        {
            var result = await new BootstrapService()
                .PushAsync(ws, progress, _state).ConfigureAwait(true);

            if (result.Success)
            {
                StatusMessage =
                    $"首包上传完成：普通文件 {result.FileCount} 个 / " +
                    $"{ChangeRowViewModel.FormatBytes(result.TotalBytes)} / " +
                    $"{result.Elapsed.TotalSeconds:N1}s" +
                    (result.GitHistoryIncluded ? "；Git 完整历史已核验" : "");
                _state.AppendHistory(ws.Id, "BootstrapUpload", "OK", StatusMessage);
            }
            else
            {
                StatusMessage = $"首包上传失败：{result.Error}";
                _state.AppendHistory(ws.Id, "BootstrapUpload", "Failed", result.Error);
            }
        }
        catch (BootstrapException ex)
        {
            StatusMessage = $"[{ex.Code}] {ex.Message}";
            _state.AppendHistory(ws.Id, "BootstrapUpload", "Failed", ex.Message);
        }
        catch (Exception ex)
        {
            StatusMessage = $"首包上传失败：{ex.Message}";
            _state.AppendHistory(ws.Id, "BootstrapUpload", "Failed", ex.Message);
        }
        finally
        {
            LoadHistoryRows();
            IsBusy = false;
            IsProgressIndeterminate = false;
            ProgressValue = 0;
        }
    }

    private void RefreshConflictCount() =>
        OnPropertyChanged(nameof(UnresolvedConflictCount));

    [RelayCommand]
    private async Task ImportSshHostsAsync()
    {
        var localRoot = IOPath.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ServerSync");

        var existing = _repo.Workspaces
            .Select(ws => ws.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hosts = _sshEnv.Hosts
            .Where(host => !existing.Contains(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (hosts.Count == 0)
        {
            StatusMessage = "没有可导入的新主机";
            return;
        }

        IsBusy = true;
        StatusMessage = "正在通过 SSH 探测远端根目录…";

        var detectedRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();

        try
        {
            var probe = new RemoteRootProbe();
            foreach (var host in hosts)
            {
                if (WorkspacePathMigration.IsManagedHost(host))
                {
                    // 受控主机的 Claude 运行在受控容器里，SSH 外层 Home 不是工作区根。
                    detectedRoots[host] = WorkspacePathMigration.ConfiguredManagedRoot;
                    continue;
                }

                try
                {
                    StatusMessage = $"正在探测 {host} 的 SSH 根目录…";
                    var probeWorkspace = new Workspace
                    {
                        Name = host,
                        SshHost = host,
                        LocalPath = localRoot,
                        RemotePath = "/",
                    };
                    detectedRoots[host] = await probe
                        .DetectAsync(probeWorkspace)
                        .ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    failures.Add($"{host}：{ex.Message}");
                }
            }

            var drafts = _repo.BuildDraftsFromSshConfig(
                hosts,
                localRoot,
                remoteRootTemplate: string.Empty,
                detectedRemoteRoots: detectedRoots);

            foreach (var d in drafts)
            {
                _repo.Upsert(d);
                Workspaces.Add(d);
            }

            if (drafts.Count > 0)
            {
                SelectedWorkspace = drafts[0];
            }

            StatusMessage = failures.Count == 0
                ? $"已导入 {drafts.Count} 个主机，远端根目录来自 SSH 探测"
                : $"已导入 {drafts.Count} 个主机，{failures.Count} 个主机无法通过 SSH 探测，已跳过";

            if (drafts.Count == 0 && failures.Count > 0)
            {
                StatusMessage = $"没有导入主机：{string.Join("；", failures)}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SaveSettings()
    {
        if (SelectedWorkspace is not { } ws)
        {
            return;
        }

        _repo.Upsert(ws);
        StatusMessage = "设置已保存";
        _state.AppendHistory(ws.Id, "SaveSettings", "OK");
        LoadHistoryRows();
    }

    /// <summary>设置页绑定入口。OnSelectedWorkspaceChanged 里通过 OnPropertyChanged(nameof(Settings)) 通知刷新。</summary>
    public SyncOptions? Settings => SelectedWorkspace?.Options;

    /// <summary>重新读取本地状态库里的操作历史。历史页也提供手动刷新入口。</summary>
    [RelayCommand]
    private void RefreshHistory() => LoadHistoryRows();

    private void LoadHistoryRows()
    {
        HistoryEntries.Clear();

        var workspaceNames = Workspaces.ToDictionary(w => w.Id, w => w.Name);
        foreach (var entry in _state.GetHistory())
        {
            var workspaceName = entry.WorkspaceId is { } id && workspaceNames.TryGetValue(id, out var name)
                ? name
                : entry.WorkspaceId?.ToString() ?? "全局";
            HistoryEntries.Add(new HistoryRowViewModel(entry, workspaceName));
        }
    }

    // ---------- 事件处理 ----------

    private void OnStatusesUpdated(IReadOnlyList<WorkspaceSnapshotStatus> statuses) =>
        RunOnUi(() =>
        {
            SessionStatuses.Clear();
            foreach (var s in statuses)
            {
                SessionStatuses.Add(s);
            }

            EngineStatus = statuses.Count == 0
                ? "无后台同步目录"
                : $"{statuses.Count} 个后台同步目录，{statuses.Count(s => s.Paused || s.Halted)} 个暂停或异常";

            LoadHistoryRows();
        });

    private void OnHaltDetected(SafetyHalt halt) =>
        RunOnUi(() =>
        {
            ActiveHalt = halt;
            HaltDiagnosis = SafetyBridge.Diagnose(halt.Status, halt.LastError);
            StatusMessage = $"同步已暂停：{HaltDiagnosis.Title}";
            LoadHistoryRows();
        });

    private void OnFileDropDetected(FileDropAlert alert) =>
        RunOnUi(() =>
        {
            ActiveDropAlert = alert;
            StatusMessage =
                $"检测到文件数骤降（{alert.Side}）：" +
                $"{alert.PreviousFiles} → {alert.CurrentFiles}。{alert.Verdict.Reason}";
            LoadHistoryRows();
        });

    private void OnEngineError(string message) =>
        RunOnUi(() => EngineStatus = $"引擎异常：{message}");

    private static void RunOnUi(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } d && !d.CheckAccess())
        {
            d.Invoke(action);
        }
        else
        {
            action();
        }
    }

    private void ClearPlan()
    {
        CurrentPlan = null;
        _engineExcludedConflictCount = 0;
        Changes.Clear();
        Conflicts.Clear();
        PlanSummary = string.Empty;
        NeedsDeleteConfirmation = false;
        DeleteConfirmationToken = string.Empty;
        TypedConfirmation = string.Empty;

        OnPropertyChanged(nameof(HasPlan));
        RefreshConflictCount();
    }

    private void RefreshCommands()
    {
        ScanCommand.NotifyCanExecuteChanged();
        ExecuteCommand.NotifyCanExecuteChanged();
        BootstrapCommand.NotifyCanExecuteChanged();
        BootstrapUploadCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExecutePlan));
    }

    public async ValueTask DisposeAsync()
    {
        var check = _connectionCheckCts;
        _connectionCheckCts = null;
        check?.Cancel();
        if (_monitor is not null)
        {
            await _monitor.DisposeAsync().ConfigureAwait(false);
            _monitor = null;
        }

        _opCts?.Dispose();
        _claudeSessionProbeCts?.Cancel();
        _claudeSessionProbeCts?.Dispose();
        _remoteRootProbeCts?.Cancel();
        _remoteRootProbeCts?.Dispose();
        _state.Dispose();
    }
}
