using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Mutagen;

public sealed class MutagenVersionMismatchException(string expected, string actual)
    : Exception($"Mutagen 版本不匹配：期望 {expected}，实际 {actual}。" +
                "JSON 输出格式未保证跨版本稳定，请重跑契约测试后更新锁定版本。")
{
    public string Expected { get; } = expected;

    public string Actual { get; } = actual;
}

/// <summary>
/// Mutagen CLI 封装。所有状态读取走 --template='{{ json . }}'，
/// 绝不解析人类可读文本。见规格 §3.2。
/// </summary>
public sealed class MutagenBridge(string mutagenPath, ProcessRunner? runner = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    private const string JsonTemplate = "{{ json . }}";

    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    public string MutagenPath { get; } = mutagenPath;

    // ---------- 版本 ----------

    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        var r = await _runner.RunAsync(
            MutagenPath, ["version"], TimeSpan.FromSeconds(15), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException($"mutagen version 失败：{r.Combined}", r);
        }

        return r.StdOut.Trim();
    }

    /// <summary>校验版本，与锁定值不符则抛异常拒绝启动。</summary>
    public async Task EnsureVersionAsync(string pinnedVersion, CancellationToken ct = default)
    {
        var actual = await GetVersionAsync(ct).ConfigureAwait(false);
        if (!actual.Equals(pinnedVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new MutagenVersionMismatchException(pinnedVersion, actual);
        }
    }

    // ---------- 守护进程 ----------

    public async Task<bool> StartDaemonAsync(CancellationToken ct = default)
    {
        var r = await _runner.RunAsync(
            MutagenPath, ["daemon", "start"], TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);

        // 已在运行时也返回非零，视为成功
        return r.Success || r.Combined.Contains("already running", StringComparison.OrdinalIgnoreCase);
    }

    public Task<ProcessResult> StopDaemonAsync(CancellationToken ct = default) =>
        _runner.RunAsync(MutagenPath, ["daemon", "stop"], TimeSpan.FromSeconds(30), ct: ct);

    // ---------- 会话查询 ----------

    /// <summary>列出会话。workspaceId 为 null 时列出所有带 serversync 标签的会话。</summary>
    public async Task<List<MutagenSession>> ListAsync(
        Guid? workspaceId = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "sync", "list" };

        args.Add("--label-selector");
        args.Add(workspaceId.HasValue
            ? MutagenLabels.Selector(workspaceId.Value)
            : MutagenLabels.AnySelector);

        args.Add($"--template={JsonTemplate}");

        var r = await _runner.RunAsync(
            MutagenPath, args, TimeSpan.FromSeconds(20), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException($"mutagen sync list 失败：{r.Combined}", r);
        }

        return ParseSessions(r.StdOut);
    }

    /// <summary>解析 JSON 输出。空输出与 null 都视为空列表。</summary>
    public static List<MutagenSession> ParseSessions(string json)
    {
        var trimmed = json.Trim();
        if (trimmed.Length == 0 || trimmed == "null")
        {
            return [];
        }

        // 顶层是 Session 数组；但单会话模板可能返回对象
        if (trimmed.StartsWith('{'))
        {
            var single = JsonSerializer.Deserialize<MutagenSession>(trimmed, JsonOptions);
            return single is null ? [] : [single];
        }

        return JsonSerializer.Deserialize<List<MutagenSession>>(trimmed, JsonOptions) ?? [];
    }

    // ---------- 会话生命周期 ----------

    public async Task<string> CreateAsync(
        Workspace ws,
        WorkMode mode,
        CancellationToken ct = default)
    {
        var existing = await ListAsync(ct: ct).ConfigureAwait(false);
        EnsureNoOverlappingSessions(ws, existing);
        var args = BuildCreateArgs(ws, mode);

        var r = await _runner.RunAsync(
            MutagenPath, args, TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException($"创建同步会话失败：{r.Combined}", r);
        }

        return SessionName(ws);
    }

    /// <summary>构造 create 参数。见规格 §3.4。</summary>
    public static List<string> BuildCreateArgs(Workspace ws, WorkMode mode)
    {
        var args = new List<string>
        {
            "sync", "create",
            "--name", SessionName(ws),
            "--label", MutagenLabels.Selector(ws.Id),
        };

        // 同步模式
        args.Add("--mode");
        args.Add(mode == WorkMode.Mirror ? "one-way-replica" : "two-way-safe");

        // 监听模式：实时用 portable，手动/镜像用 no-watch（靠 flush 触发）
        args.Add("--watch-mode");
        args.Add(mode == WorkMode.Realtime ? "portable" : "no-watch");

        // 暖存保持默认（~/.mutagen），不污染同步目录 —— DiffScanner 干净预览的前提

        // .git 由 GitHistoryBridge 负责对象/引用交接，不通过 Mutagen 逐文件覆盖。
        foreach (var rule in Workspace.BuildWorktreeExcludeRules(ws.ExcludeRules))
        {
            args.Add("--ignore");
            args.Add(rule);
        }

        // 端点：alpha=本地，beta=远端（身份固定，与操作角色无关）
        args.Add(ws.LocalPath);
        args.Add(RemoteUrl(ws));

        return args;
    }

    public static string SessionName(Workspace ws)
    {
        var identity = JsonSerializer.Serialize(new[]
        {
            ws.SshHost.Trim().ToLowerInvariant(), ws.SshUser ?? "", ws.SshPort?.ToString() ?? "",
            ws.LocalPath.Trim().Replace('/', '\\').TrimEnd('\\').ToUpperInvariant(),
            ws.RemotePath.Trim().Replace('\\', '/').TrimEnd('/'),
        });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
        return $"serversync-{ws.Id:N}-{hash}";
    }

    public static string SessionTarget(MutagenSession session) =>
        string.IsNullOrWhiteSpace(session.Name) ? session.Identifier : session.Name;

    /// <summary>当前目录对的会话；不混入同主机其他项目的冲突或暂停状态。</summary>
    public async Task<List<MutagenSession>> ListForPairAsync(Workspace ws, CancellationToken ct = default) =>
        (await ListAsync(ws.Id, ct).ConfigureAwait(false))
            .Where(session => SessionMatchesWorkspace(session, ws)).ToList();

    /// <summary>仅重建当前目录对的过期配置；旧版本会话直接复用，保留引擎基线及暂停状态。</summary>
    public async Task<List<MutagenSession>> ReconcilePairAsync(Workspace ws, WorkMode mode,
        CancellationToken ct = default)
    {
        var matching = await ListForPairAsync(ws, ct).ConfigureAwait(false);
        if (matching.Count > 1)
            throw new InvalidOperationException("当前目录对存在重复同步会话，请先处理重复会话");
        foreach (var session in matching.Where(s => !SessionMatchesWorkspace(s, ws, mode)).ToList())
        {
            var result = await TerminateAsync(SessionTarget(session), ct).ConfigureAwait(false);
            if (!result.Success) throw new ProcessException($"更新当前目录同步配置失败：{result.Combined}", result);
            matching.Remove(session);
        }
        return matching;
    }

    /// <summary>防止不同目录对交叉写入同一个目录或其子目录。</summary>
    public static void EnsureNoOverlappingSessions(Workspace ws, IEnumerable<MutagenSession> sessions)
    {
        foreach (var session in sessions)
        {
            var local = session.Alpha.Path?.Replace('/', '\\').TrimEnd('\\');
            var requestedLocal = ws.LocalPath.Replace('/', '\\').TrimEnd('\\');
            var remote = session.Beta.Path?.TrimEnd('/');
            var requestedRemote = ws.RemotePath.TrimEnd('/');
            var sameHost = string.Equals(session.Beta.Host, HostPart(ws.SshHost), StringComparison.OrdinalIgnoreCase);
            if (Overlaps(local, requestedLocal, '\\', StringComparison.OrdinalIgnoreCase) ||
                (sameHost && Overlaps(remote, requestedRemote, '/', StringComparison.Ordinal)))
                throw new InvalidOperationException($"同步目录与已有会话重叠：{SessionTarget(session)}（{session.Alpha.Path} ↔ {session.Beta.Path}），未创建重复会话");
        }

        static bool Overlaps(string? left, string right, char separator, StringComparison comparison) =>
            left is not null && (string.Equals(left, right, comparison) ||
                left.StartsWith(right + separator, comparison) || right.StartsWith(left + separator, comparison));
    }

    public static string RemoteUrl(Workspace ws)
    {
        var hostPart = string.IsNullOrWhiteSpace(ws.SshUser)
            ? ws.SshHost
            : $"{ws.SshUser}@{ws.SshHost}";

        return $"{hostPart}:{ws.RemotePath}";
    }

    /// <summary>
    /// 判断已有 Mutagen 会话是否仍绑定当前工作区的两端路径。
    /// 工作区可以复用并切换同步目录；此时旧会话不能继续 flush，否则差异会一直重复。
    /// </summary>
    public static bool SessionMatchesWorkspace(
        MutagenSession session,
        Workspace ws,
        WorkMode? expectedMode = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(ws);

        if (!LocalPathsEqual(session.Alpha.Path, ws.LocalPath) ||
            !RemotePathsEqual(session.Beta.Path, ws.RemotePath))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(session.Beta.Protocol) &&
            !string.Equals(session.Beta.Protocol, "ssh", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedHost = HostPart(ws.SshHost);
        if (!string.IsNullOrWhiteSpace(session.Beta.Host) &&
            !string.Equals(session.Beta.Host, expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedUser = ws.SshUser;
        if (string.IsNullOrWhiteSpace(expectedUser) && ws.SshHost.Contains('@'))
            expectedUser = ws.SshHost[..ws.SshHost.LastIndexOf('@')];
        if (!string.IsNullOrWhiteSpace(expectedUser) &&
            !string.IsNullOrWhiteSpace(session.Beta.User) &&
            !string.Equals(session.Beta.User, expectedUser, StringComparison.Ordinal))
        {
            return false;
        }

        if (expectedMode is { } mode && !SessionConfigurationMatches(session, ws, mode))
        {
            return false;
        }

        return true;
    }

    private static bool SessionConfigurationMatches(
        MutagenSession session,
        Workspace ws,
        WorkMode mode)
    {
        var expectedSyncMode = mode == WorkMode.Mirror
            ? "one-way-replica"
            : "two-way-safe";
        var expectedWatchMode = mode == WorkMode.Realtime ? "portable" : "no-watch";

        if (!string.Equals(session.Mode, expectedSyncMode, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(session.Watch?.Mode, expectedWatchMode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedRules = Workspace.BuildWorktreeExcludeRules(ws.ExcludeRules);
        var actualRules = session.Ignore?.Paths ?? [];
        return actualRules.Count == expectedRules.Count &&
               expectedRules.All(rule => actualRules.Contains(rule, StringComparer.Ordinal));
    }

    private static bool LocalPathsEqual(string? actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var left = actual.Trim().Replace('/', '\\').TrimEnd('\\');
        var right = expected.Trim().Replace('/', '\\').TrimEnd('\\');
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RemotePathsEqual(string? actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var left = actual.Trim().Replace('\\', '/');
        var right = expected.Trim().Replace('\\', '/');
        while (left.Length > 1 && left.EndsWith('/'))
        {
            left = left[..^1];
        }

        while (right.Length > 1 && right.EndsWith('/'))
        {
            right = right[..^1];
        }

        return string.Equals(left, right, StringComparison.Ordinal);
    }

    private static string HostPart(string value)
    {
        var at = value.LastIndexOf('@');
        return at >= 0 && at < value.Length - 1 ? value[(at + 1)..] : value;
    }

    public Task<ProcessResult> FlushAsync(string sessionName, CancellationToken ct = default) =>
        _runner.RunAsync(
            MutagenPath, ["sync", "flush", sessionName], TimeSpan.FromMinutes(30), ct: ct);

    public Task<ProcessResult> PauseAsync(string sessionName, CancellationToken ct = default) =>
        _runner.RunAsync(MutagenPath, ["sync", "pause", sessionName], TimeSpan.FromSeconds(30), ct: ct);

    public Task<ProcessResult> ResumeAsync(string sessionName, CancellationToken ct = default) =>
        _runner.RunAsync(MutagenPath, ["sync", "resume", sessionName], TimeSpan.FromMinutes(2), ct: ct);

    /// <summary>清除会话历史。未删内容会被当作新内容推回——用于撤销误删。</summary>
    public Task<ProcessResult> ResetAsync(string sessionName, CancellationToken ct = default) =>
        _runner.RunAsync(MutagenPath, ["sync", "reset", sessionName], TimeSpan.FromMinutes(5), ct: ct);

    /// <summary>删除会话。官方明确：不会删除任何端点文件。</summary>
    public Task<ProcessResult> TerminateAsync(string sessionName, CancellationToken ct = default) =>
        _runner.RunAsync(
            MutagenPath, ["sync", "terminate", sessionName], TimeSpan.FromSeconds(60), ct: ct);
}
