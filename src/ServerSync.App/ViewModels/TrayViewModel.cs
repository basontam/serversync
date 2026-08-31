using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Platform;

namespace ServerSync.App.ViewModels;

/// <summary>工作区在 UI 上的实时状态。</summary>
public sealed partial class WorkspaceStatusViewModel : ObservableObject
{
    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private WorkMode _mode = WorkMode.Realtime;

    [ObservableProperty]
    private string _statusText = "未连接";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isHalted;

    [ObservableProperty]
    private int _conflictCount;

    [ObservableProperty]
    private int _problemCount;

    [ObservableProperty]
    private ulong _localFiles;

    [ObservableProperty]
    private ulong _remoteFiles;

    [ObservableProperty]
    private string? _currentFile;

    [ObservableProperty]
    private double _progress;

    public string ModeLabel => Mode switch
    {
        WorkMode.Realtime => "实时",
        WorkMode.Manual => "手动",
        WorkMode.Mirror => "镜像",
        _ => "未知",
    };

    /// <summary>实时模式保护力度弱于手动模式，UI 需明示。</summary>
    public string ProtectionHint => Mode == WorkMode.Realtime
        ? "变更立即双向同步，误删依赖定期快照回滚"
        : "执行前逐项确认，删除进回收站保留 14 天";
}

public sealed partial class TrayViewModel : ObservableObject
{
    private readonly MutagenBridge? _bridge;

    public TrayViewModel()
    {
        MutagenPath = ToolLocator.FindMutagen();
        TtmuxPath = ToolLocator.FindTtmux();
        SshEnv = SshConfigReader.Inspect();

        if (MutagenPath is not null)
        {
            _bridge = new MutagenBridge(MutagenPath);
        }

        // 从 ssh config 预填可选工作区
        foreach (var host in SshEnv.Hosts)
        {
            AvailableHosts.Add(host);
        }

        EngineStatus = MutagenPath is null
            ? "引擎缺失"
            : "引擎就绪";
    }

    public string? MutagenPath { get; }

    public string? TtmuxPath { get; }

    public SshEnvironment SshEnv { get; }

    public ObservableCollection<string> AvailableHosts { get; } = [];

    public ObservableCollection<WorkspaceStatusViewModel> Workspaces { get; } = [];

    [ObservableProperty]
    private string _engineStatus = string.Empty;

    [ObservableProperty]
    private WorkspaceStatusViewModel? _selectedWorkspace;

    [ObservableProperty]
    private bool _isBusy;

    public bool IsEngineReady => MutagenPath is not null;

    public bool IsTtmuxReady => TtmuxPath is not null;

    /// <summary>环境未就绪时的待办清单。</summary>
    public IReadOnlyList<string> Blockers
    {
        get
        {
            var list = new List<string>();
            if (MutagenPath is null)
            {
                list.Add("未找到 mutagen.exe");
            }

            if (TtmuxPath is null)
            {
                list.Add("未找到 ttmux.exe");
            }

            if (SshEnv.SshPath is null)
            {
                list.Add("未找到 ssh.exe");
            }

            if (!SshEnv.AgentRunning)
            {
                list.Add("ssh-agent 未运行");
            }

            return list;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_bridge is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var sessions = await _bridge.ListAsync().ConfigureAwait(true);
            ApplySessions(sessions);
            EngineStatus = sessions.Count == 0
                ? "引擎就绪（无会话）"
                : $"引擎就绪（{sessions.Count} 个会话）";
        }
        catch (Exception ex)
        {
            EngineStatus = $"引擎异常：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplySessions(IReadOnlyList<MutagenSession> sessions)
    {
        Workspaces.Clear();

        foreach (var s in sessions)
        {
            var vm = new WorkspaceStatusViewModel
            {
                Name = s.Name ?? s.Identifier,
                StatusText = s.Paused ? "已暂停" : s.Status,
                IsConnected = s.Alpha.Connected && s.Beta.Connected,
                IsHalted = s.IsHalted,
                ConflictCount = s.ConflictCount,
                LocalFiles = s.Alpha.Files,
                RemoteFiles = s.Beta.Files,
            };

            var problems =
                (s.Alpha.ScanProblems?.Count ?? 0) +
                (s.Alpha.TransitionProblems?.Count ?? 0) +
                (s.Beta.ScanProblems?.Count ?? 0) +
                (s.Beta.TransitionProblems?.Count ?? 0);
            vm.ProblemCount = problems;

            if (s.Beta.StagingProgress is { } sp)
            {
                vm.CurrentFile = sp.Path;
                vm.Progress = sp.Fraction;
            }

            Workspaces.Add(vm);
        }

        SelectedWorkspace ??= Workspaces.FirstOrDefault();
    }

    [RelayCommand]
    private static void Exit() => System.Windows.Application.Current.Shutdown();
}
