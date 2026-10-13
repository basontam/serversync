using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Safety;

namespace ServerSync.Core.Observability;

public sealed record WorkspaceSnapshotStatus(
    Guid WorkspaceId,
    string SessionName,
    string SessionId,
    string Status,
    bool Paused,
    bool Halted,
    string? LastError,
    bool Connected,
    ulong CycleCount,
    ulong AlphaFiles,
    ulong BetaFiles,
    ulong AlphaBytes,
    ulong BetaBytes,
    int ConflictCount,
    int ProblemCount,
    string? CurrentFile,
    double Progress,
    string? LocalPath = null,
    string? RemotePath = null);

/// <summary>安全机制触发（Mutagen halt）。</summary>
public sealed record SafetyHalt(
    Guid WorkspaceId,
    string SessionName,
    string Status,
    string LastError);

/// <summary>文件数骤降告警（实时模式的事后保护）。</summary>
public sealed record FileDropAlert(
    Guid WorkspaceId,
    string SessionName,
    Endpoint Side,
    ulong PreviousFiles,
    ulong CurrentFiles,
    DropVerdict Verdict);

/// <summary>
/// 会话状态监控。
/// 轮询 mutagen sync list（JSON），差分推送状态变化、冲突、问题、halt、骤降告警。
///
/// 为什么轮询 list 而不用 sync monitor：
///   monitor 是长驻流式输出且一次只跟一个会话，我们要同时看多个工作区。
/// </summary>
public sealed class SessionMonitor : IAsyncDisposable
{
    private readonly MutagenBridge _bridge;
    private readonly StateStore _store;
    private readonly DeleteGuardPolicy _policy;
    private readonly TimeSpan _interval;

    private readonly Dictionary<string, WorkspaceSnapshotStatus> _last = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public SessionMonitor(
        MutagenBridge bridge,
        StateStore store,
        DeleteGuardPolicy? policy = null,
        TimeSpan? interval = null)
    {
        _bridge = bridge;
        _store = store;
        _policy = policy ?? new DeleteGuardPolicy();
        _interval = interval ?? TimeSpan.FromSeconds(2);
    }

    public event Action<IReadOnlyList<WorkspaceSnapshotStatus>>? StatusesUpdated;

    public event Action<SafetyHalt>? SafetyHaltDetected;

    public event Action<FileDropAlert>? FileDropDetected;

    public event Action<string>? EngineError;

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _loop = RunLoopAsync(_cts.Token);
    }

    public async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct).ConfigureAwait(false);
                backoff = TimeSpan.Zero;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                EngineError?.Invoke(ex.Message);

                // 指数退避，上限 30s。daemon 挂掉时尝试重启。
                backoff = backoff == TimeSpan.Zero
                    ? TimeSpan.FromSeconds(2)
                    : TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));

                try
                {
                    await _bridge.StartDaemonAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // 重启失败则下一轮继续退避
                }
            }

            var delay = backoff == TimeSpan.Zero ? _interval : backoff;
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>单次轮询。也可手动调用做即时刷新。</summary>
    public async Task<IReadOnlyList<WorkspaceSnapshotStatus>> PollOnceAsync(
        CancellationToken ct = default)
    {
        var sessions = await _bridge.ListAsync(ct: ct).ConfigureAwait(false);
        var statuses = new List<WorkspaceSnapshotStatus>(sessions.Count);

        foreach (var s in sessions)
        {
            var wsId = s.GetWorkspaceId();
            if (wsId is null)
            {
                continue;   // 非 ServerSync 管理的会话，跳过
            }

            var status = Project(s, wsId.Value);
            statuses.Add(status);

            var key = status.SessionId;
            _last.TryGetValue(key, out var prev);

            RecordActivityIfChanged(prev, status);
            RecordProblems(s, status);
            DetectHalt(prev, status);
            DetectFileDrop(prev, status);

            _last[key] = status;
        }

        // 清理已终止会话的缓存
        var alive = statuses.Select(x => x.SessionId).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in _last.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            _last.Remove(stale);
        }

        StatusesUpdated?.Invoke(statuses);
        return statuses;
    }

    private static WorkspaceSnapshotStatus Project(MutagenSession s, Guid wsId)
    {
        var problems =
            (s.Alpha.ScanProblems?.Count ?? 0) +
            (s.Alpha.TransitionProblems?.Count ?? 0) +
            (s.Beta.ScanProblems?.Count ?? 0) +
            (s.Beta.TransitionProblems?.Count ?? 0);

        var staging = s.Beta.StagingProgress ?? s.Alpha.StagingProgress;

        return new WorkspaceSnapshotStatus(
            WorkspaceId: wsId,
            SessionName: s.Name ?? s.Identifier,
            SessionId: s.Identifier,
            Status: s.Status,
            Paused: s.Paused,
            Halted: s.IsHalted,
            LastError: s.LastError,
            Connected: s.Alpha.Connected && s.Beta.Connected,
            CycleCount: s.SuccessfulCycles,
            AlphaFiles: s.Alpha.Files,
            BetaFiles: s.Beta.Files,
            AlphaBytes: s.Alpha.TotalFileSize,
            BetaBytes: s.Beta.TotalFileSize,
            ConflictCount: s.ConflictCount,
            ProblemCount: problems,
            CurrentFile: staging?.Path,
            Progress: staging?.Fraction ?? 0,
            LocalPath: s.Alpha.Path,
            RemotePath: $"{s.Beta.Host}:{s.Beta.Path}");
    }

    /// <summary>
    /// 只在统计量真的变化时记一条活动。
    /// 注意：Mutagen 不提供"本次同步了哪些文件"的逐项清单，
    /// 因此活动流是【采样近似】，不是完整审计日志。
    /// </summary>
    private void RecordActivityIfChanged(
        WorkspaceSnapshotStatus? prev,
        WorkspaceSnapshotStatus now)
    {
        var changed = prev is null
                      || prev.CycleCount != now.CycleCount
                      || prev.AlphaFiles != now.AlphaFiles
                      || prev.BetaFiles != now.BetaFiles
                      || prev.AlphaBytes != now.AlphaBytes
                      || prev.BetaBytes != now.BetaBytes;

        if (!changed)
        {
            return;
        }

        _store.AppendActivity(new SyncActivityRecord
        {
            WorkspaceId = now.WorkspaceId,
            SessionId = now.SessionId,
            CycleCount = now.CycleCount,
            AlphaFiles = now.AlphaFiles,
            BetaFiles = now.BetaFiles,
            AlphaBytes = now.AlphaBytes,
            BetaBytes = now.BetaBytes,
            CurrentFile = now.CurrentFile,
            Status = now.Status,
        });
    }

    private void RecordProblems(MutagenSession s, WorkspaceSnapshotStatus status)
    {
        if (status.ProblemCount == 0)
        {
            return;
        }

        var rows = new List<(string, string, string?, string)>();

        Collect("alpha", "scan", s.Alpha.ScanProblems);
        Collect("alpha", "transition", s.Alpha.TransitionProblems);
        Collect("beta", "scan", s.Beta.ScanProblems);
        Collect("beta", "transition", s.Beta.TransitionProblems);

        if (rows.Count > 0)
        {
            _store.AppendProblems(status.WorkspaceId, status.SessionId, rows);
        }

        void Collect(string endpoint, string kind, List<MutagenProblem>? problems)
        {
            if (problems is null)
            {
                return;
            }

            foreach (var p in problems)
            {
                rows.Add((endpoint, kind, p.Path, p.Error));
            }
        }
    }

    private void DetectHalt(WorkspaceSnapshotStatus? prev, WorkspaceSnapshotStatus now)
    {
        if (!now.Halted)
        {
            return;
        }

        // 仅在状态跃变时触发一次，避免重复告警
        if (prev is { Halted: true } && prev.LastError == now.LastError)
        {
            return;
        }

        _store.AppendHistory(
            now.WorkspaceId, "SafetyHalt", "Halted", now.LastError);

        SafetyHaltDetected?.Invoke(new SafetyHalt(
            now.WorkspaceId, now.SessionName, now.Status, now.LastError ?? "未知错误"));
    }

    /// <summary>
    /// 文件数骤降检测。补 Mutagen 的盲区——它只管根级删除/清空。
    /// 直接消费 EndpointState.files，无需自己扫描。
    /// </summary>
    private void DetectFileDrop(WorkspaceSnapshotStatus? prev, WorkspaceSnapshotStatus now)
    {
        if (prev is null || !now.Connected)
        {
            return;
        }

        Check(Endpoint.Local, prev.AlphaFiles, now.AlphaFiles);
        Check(Endpoint.Remote, prev.BetaFiles, now.BetaFiles);

        void Check(Endpoint side, ulong before, ulong after)
        {
            // 传输中途统计量可能短暂为 0，不作为告警依据
            if (before == 0 || after == 0)
            {
                return;
            }

            var verdict = DeleteGuard.CheckFileDrop(before, after, _policy);
            if (!verdict.IsSuspicious)
            {
                return;
            }

            _store.AppendHistory(
                now.WorkspaceId,
                "FileDropAlert",
                "Suspicious",
                $"{side}: {before} → {after}，{verdict.Reason}");

            FileDropDetected?.Invoke(new FileDropAlert(
                now.WorkspaceId, now.SessionName, side, before, after, verdict));
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
