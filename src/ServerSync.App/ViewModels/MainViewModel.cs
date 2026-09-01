using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using ServerSync.Core.Safety;
using ServerSync.Core.Scanning;
using ServerSync.Core.Services;
using ServerSync.Core.Terminal;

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

/// <summary>冲突裁决行。四选一，见规格 §4.2。</summary>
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

    public MainViewModel()
    {
        _configStore = new ConfigStore();
        _repo = new WorkspaceRepository(_configStore);
        _state = new StateStore(StateStore.DefaultPath);
        _sshEnv = SshConfigReader.Inspect();

        MutagenPath = ToolLocator.FindMutagen();
        TtmuxPath = ToolLocator.FindTtmux();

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
        RefreshEnvironmentStatus();

        // 对齐原版 .task { await checkStatus(showResult: false) }：启动时静默体检一次
        _ = CheckConnectionAsync();
    }

    // ---------- 环境 ----------

    public string? MutagenPath { get; }

    public string? TtmuxPath { get; }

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

        // agent 仅在私钥带 passphrase 时才必需
        if (_sshEnv.NeedsAgent && !_sshEnv.AgentRunning)
        {
            Blockers.Add("ssh-agent 未运行，且私钥带 passphrase");
        }

        HasBlockers = Blockers.Count > 0;
        EnvironmentSummary = HasBlockers
            ? $"{Blockers.Count} 项待处理"
            : "环境就绪";
    }

    // ---------- 连接体检（对齐原版 checkStatus + statusSection） ----------

    public ObservableCollection<HealthCheckItem> HealthItems { get; } = [];

    [ObservableProperty]
    private string _connectionLabel = "未检查";

    [ObservableProperty]
    private bool _isChecking;

    [RelayCommand]
    private async Task CheckConnectionAsync()
    {
        if (SelectedWorkspace is not { } ws || IsChecking)
        {
            return;
        }

        IsChecking = true;
        ConnectionLabel = "检查中…";

        try
        {
            var health = await new HealthService()
                .CheckAsync(ws).ConfigureAwait(true);

            HealthItems.Clear();
            foreach (var item in health.Items)
            {
                HealthItems.Add(item);
            }

            ConnectionLabel = health.Label;

            _state.AppendHistory(
                ws.Id, "Check Status",
                health.SshOk ? "Success" : "Failed",
                string.Join("\n", health.Items.Select(i => $"{i.Name}: {i.Detail}")));

            // 对齐原版：健康时顺带提示哪个账号 / 哪个目录，需关注时列问题清单
            StatusMessage = health.Health == ConnectionHealth.Healthy
                ? $"{ws.Name} 就绪（{health.AuthSummary}）"
                : string.Join("；", health.Items.Where(i => !i.Ok).Select(i => $"{i.Name} {i.Detail}"));
        }
        catch (Exception ex)
        {
            ConnectionLabel = "检查失败";
            StatusMessage = $"体检失败：{ex.Message}";
        }
        finally
        {
            IsChecking = false;
        }
    }

    // ---------- 远端子目录（对齐原版 remoteProjectDirectories + chooseRemoteDirectory） ----------

    public ObservableCollection<string> RemoteSubdirs { get; } = [];

    [ObservableProperty]
    private string? _selectedRemoteSubdir;

    [ObservableProperty]
    private bool _isScanningRemote;

    /// <summary>子目录列表所属的远端根（扫描时的 RemotePath）。</summary>
    [ObservableProperty]
    private string _remoteScanRoot = string.Empty;

    [ObservableProperty]
    private string _newSubdirName = string.Empty;

    [ObservableProperty]
    private bool _isCreatingSubdir;

    [RelayCommand]
    private async Task ScanRemoteSubdirsAsync()
    {
        if (SelectedWorkspace is not { } ws || IsScanningRemote)
        {
            return;
        }

        IsScanningRemote = true;
        StatusMessage = "扫描远端子目录…";

        try
        {
            var dirs = await new RemoteDirectoryBrowser()
                .ListAsync(ws).ConfigureAwait(true);

            RemoteSubdirs.Clear();
            foreach (var d in dirs)
            {
                RemoteSubdirs.Add(d);
            }

            RemoteScanRoot = ws.RemotePath;

            // 对齐原版语义：列表为空也是有效信息（远端根下没有子目录）
            StatusMessage = dirs.Count == 0
                ? $"{ws.SshHost}:{ws.RemotePath} 下没有子目录"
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
            await new RemoteDirectoryBrowser()
                .CreateSubdirAsync(ws, name).ConfigureAwait(true);

            // 创建后立即设到 RemotePath 并刷新列表
            var fullPath = $"{RemoteScanRoot.TrimEnd('/')}/{name}";
            ws.RemotePath = fullPath;
            NewSubdirName = string.Empty;
            await ScanRemoteSubdirsAsync().ConfigureAwait(true);
            SelectedRemoteSubdir = name;
            StatusMessage = $"已创建 {fullPath}（已设为 RemotePath）";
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
        // 不自动保存 —— 由保存设置按钮持久化，避免扫描浏览误改配置。
        if (value is null || SelectedWorkspace is not { } ws || RemoteScanRoot.Length == 0)
        {
            return;
        }

        ws.RemotePath = $"{RemoteScanRoot.TrimEnd('/')}/{value}";
        OnPropertyChanged(nameof(Settings));
        StatusMessage = $"远端目录已设为 {ws.RemotePath}（保存工作区后生效于会话）";
    }

    // ---------- 工作区 ----------

    public ObservableCollection<Workspace> Workspaces { get; } = [];

    [ObservableProperty]
    private Workspace? _selectedWorkspace;

    partial void OnSelectedWorkspaceChanged(Workspace? value)
    {
        if (value is not null)
        {
            _repo.Select(value.Id);
            CurrentMode = value.Options.WorkMode;
        }

        ClearPlan();
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(Settings));   // 设置页重新读取新工作区的 Options
        RefreshCommands();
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
        OnPropertyChanged(nameof(ProtectionHint));
        OnPropertyChanged(nameof(IsManualLike));
    }

    public string ModeDescription => CurrentMode switch
    {
        WorkMode.Realtime => "两端改动自动双向同步",
        WorkMode.Manual => "扫描差异 → 确认 → 执行",
        WorkMode.Mirror => "单向覆盖，目标端成为源端副本",
        _ => "",
    };

    /// <summary>实时模式保护力度弱于手动模式，UI 必须明示。</summary>
    public string ProtectionHint => CurrentMode == WorkMode.Realtime
        ? "变更立即生效，误删依赖定期快照回滚（会话级粒度）"
        : "执行前逐项确认，删除进回收站保留 14 天";

    public bool IsManualLike => CurrentMode != WorkMode.Realtime;

    public bool CanOperate => IsEngineReady && SelectedWorkspace is not null && !IsBusy;

    // ---------- 忙碌状态 ----------

    [ObservableProperty]
    private bool _isBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOperate));
        RefreshCommands();
    }

    [ObservableProperty]
    private string _statusMessage = "就绪";

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    // ---------- 会话状态 ----------

    public ObservableCollection<WorkspaceSnapshotStatus> SessionStatuses { get; } = [];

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

    // WPF 在某些容器里把 Run.Text 默认升为 TwoWay，需要可写属性。
    // 真正的值在 Conflicts 变化时通过 UnresolvedConflictCount = 计算结果 同步。
    [ObservableProperty]
    private int _unresolvedConflictCount;

    public bool CanExecutePlan =>
        CurrentPlan is not null
        && !IsBusy
        && UnresolvedConflictCount == 0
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
        if (SelectedWorkspace is not { } ws || IsBusy)
        {
            return;
        }

        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "扫描两端…";
        ClearPlan();

        _opCts = new CancellationTokenSource();

        try
        {
            var localTask = Task.Run(
                () => new LocalScanner().Scan(ws.LocalPath, ws.ExcludeRules, ct: _opCts.Token),
                _opCts.Token);

            var remote = await new RemoteScanner()
                .ScanAsync(ws.SshHost, ws.RemotePath, ws.ExcludeRules, ct: _opCts.Token)
                .ConfigureAwait(true);

            var local = await localTask.ConfigureAwait(true);

            // 取最近基线做三方比较；无基线则退化为双方比较
            var baselineInfo = _state.GetLatestSnapshot(ws.Id);
            var baseline = baselineInfo is null
                ? DiffScanner.NoBaseline
                : _state.LoadSnapshotEntries(baselineInfo.Id)
                    .ToDictionary(e => e.Path, e => e, StringComparer.Ordinal);

            var scanner = new DiffScanner(ws.Options);

            var plan = CurrentMode == WorkMode.Mirror
                ? scanner.PlanMirror(
                    local.Entries, remote.Entries, ChangeFlow.LocalToRemote,
                    ws.Name, ws.LocalPath, ws.RemotePath)
                : scanner.PlanMerge(
                    baseline, local.Entries, remote.Entries,
                    ws.Name, ws.LocalPath, ws.RemotePath);

            ApplyPlan(plan, ws, remote.FileCount, local, baselineInfo is null);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描已取消";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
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
            Conflicts.Add(new ConflictRowViewModel(cf));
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
            : $"扫描完成，共 {plan.Changes.Count} 项变更";

        OnPropertyChanged(nameof(HasPlan));
        UnresolvedConflictCount = UnresolvedConflictCount;  // 空 setter + 读 getter 触发 INPC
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

        try
        {
            var sessionName = MutagenBridge.SessionName(ws);
            var sessions = await _bridge.ListAsync(ws.Id).ConfigureAwait(true);

            if (sessions.Count == 0)
            {
                await _bridge.CreateAsync(ws, CurrentMode).ConfigureAwait(true);
                StatusMessage = "会话已创建，同步进行中";
            }
            else
            {
                var result = await _bridge.FlushAsync(sessionName).ConfigureAwait(true);
                StatusMessage = result.Success
                    ? "同步完成"
                    : $"同步失败：{result.Combined}";
            }

            _state.AppendHistory(ws.Id, CurrentMode.ToString(), "OK", PlanSummary);
            ClearPlan();
        }
        catch (Exception ex)
        {
            StatusMessage = $"执行失败：{ex.Message}";
            _state.AppendHistory(ws.Id, CurrentMode.ToString(), "Failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand]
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
            IsProgressIndeterminate = false;
            ProgressValue = p.OverallFraction * 100;
            StatusMessage = $"{p.Phase}：{p.Message}";
        });

        try
        {
            var result = await new BootstrapService()
                .PullAsync(ws, progress).ConfigureAwait(true);

            if (result.Success)
            {
                StatusMessage =
                    $"首包完成：{result.FileCount} 文件 / " +
                    $"{ChangeRowViewModel.FormatBytes(result.TotalBytes)} / " +
                    $"{result.Elapsed.TotalSeconds:N1}s";

                if (result.Warnings is { Count: > 0 })
                {
                    StatusMessage += $"（{result.Warnings.Count} 条告警）";
                    foreach (var w in result.Warnings)
                    {
                        _state.AppendHistory(ws.Id, "Bootstrap", "Warning", w);
                    }
                }

                _state.AppendHistory(ws.Id, "Bootstrap", "OK", StatusMessage);
            }
            else
            {
                StatusMessage = $"首包失败：{result.Error}";
                _state.AppendHistory(ws.Id, "Bootstrap", "Failed", result.Error);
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
            IsBusy = false;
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

        StatusMessage = "启动 ttmux…";

        var result = await new TtmuxLauncher(TtmuxPath)
            .OpenClaudeAsync(ws).ConfigureAwait(true);

        StatusMessage = result.Success
            ? result.Message ?? $"已在 ttmux 打开 {result.WorkspaceName}"
            : $"启动失败：{result.Message}";

        _state.AppendHistory(
            ws.Id, "OpenClaude", result.Success ? "OK" : "Failed", result.Message);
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

        UnresolvedConflictCount = UnresolvedConflictCount;  // 空 setter + 读 getter 触发 INPC
        RefreshCommands();
    }

    [RelayCommand]
    private void ImportSshHosts()
    {
        var localRoot = IOPath.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ServerSync");

        var drafts = _repo.BuildDraftsFromSshConfig(
            _sshEnv.Hosts, localRoot, "/srv/example");

        if (drafts.Count == 0)
        {
            StatusMessage = "没有可导入的新主机";
            return;
        }

        foreach (var d in drafts)
        {
            _repo.Upsert(d);
            Workspaces.Add(d);
        }

        SelectedWorkspace = drafts[0];
        StatusMessage = $"已导入 {drafts.Count} 个主机，请检查路径后使用";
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
    }

    /// <summary>设置页绑定入口。OnSelectedWorkspaceChanged 里通过 OnPropertyChanged(nameof(Settings)) 通知刷新。</summary>
    public SyncOptions? Settings => SelectedWorkspace?.Options;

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
                ? "无活动会话"
                : $"{statuses.Count} 个会话";
        });

    private void OnHaltDetected(SafetyHalt halt) =>
        RunOnUi(() =>
        {
            ActiveHalt = halt;
            HaltDiagnosis = SafetyBridge.Diagnose(halt.Status, halt.LastError);
            StatusMessage = $"同步已暂停：{HaltDiagnosis.Title}";
        });

    private void OnFileDropDetected(FileDropAlert alert) =>
        RunOnUi(() =>
        {
            ActiveDropAlert = alert;
            StatusMessage =
                $"检测到文件数骤降（{alert.Side}）：" +
                $"{alert.PreviousFiles} → {alert.CurrentFiles}。{alert.Verdict.Reason}";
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
        Changes.Clear();
        Conflicts.Clear();
        PlanSummary = string.Empty;
        NeedsDeleteConfirmation = false;
        DeleteConfirmationToken = string.Empty;
        TypedConfirmation = string.Empty;

        OnPropertyChanged(nameof(HasPlan));
        UnresolvedConflictCount = UnresolvedConflictCount;  // 空 setter + 读 getter 触发 INPC
    }

    private void RefreshCommands()
    {
        ScanCommand.NotifyCanExecuteChanged();
        ExecuteCommand.NotifyCanExecuteChanged();
        BootstrapCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanExecutePlan));
    }

    public async ValueTask DisposeAsync()
    {
        if (_monitor is not null)
        {
            await _monitor.DisposeAsync().ConfigureAwait(false);
            _monitor = null;
        }

        _opCts?.Dispose();
        _state.Dispose();
    }
}
