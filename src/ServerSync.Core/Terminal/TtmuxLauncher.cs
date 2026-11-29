using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Terminal;

public sealed class TtmuxRequest
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public object? Params { get; set; }
}

public sealed class TtmuxResponse
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; set; }

    [JsonPropertyName("error")]
    public TtmuxError? Error { get; set; }
}

public sealed class TtmuxError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class TtmuxException(string message, int code = 0) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// ttmux Named Pipe 客户端。
/// 协议：\\.\pipe\ttmux，每条消息一行 JSON（行分隔）。
/// 每次调用开一个新连接，用完即关，不长期持有。
/// </summary>
public sealed class TtmuxPipeClient(string pipeName = "ttmux")
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string PipeName { get; } = pipeName;

    public async Task<JsonElement?> CallAsync(
        string method,
        object? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var to = timeout ?? TimeSpan.FromSeconds(10);

        using var pipe = new NamedPipeClientStream(
            ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        using var timeoutCts = new CancellationTokenSource(to);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await pipe.ConnectAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TtmuxException($"无法连接 ttmux（{to.TotalSeconds:0.#}s 超时）。ttmux 是否在运行？");
        }
        catch (IOException ex)
        {
            throw new TtmuxException($"ttmux 管道连接失败：{ex.Message}");
        }

        var request = new TtmuxRequest
        {
            Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Method = method,
            Params = parameters,
        };

        var payload = JsonSerializer.Serialize(request, JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(payload);

        string? line;
        try
        {
            await pipe.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
            await pipe.FlushAsync(linked.Token).ConfigureAwait(false);

            // 按行读取响应，响应超时与连接超时都应给出可显示的错误。
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            line = await reader.ReadLineAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TtmuxException($"ttmux 接口 {method} 未在 {to.TotalSeconds:0.#}s 内响应；现有会话未被关闭");
        }
        catch (IOException ex)
        {
            throw new TtmuxException($"ttmux 接口 {method} 通信失败：{ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            throw new TtmuxException("ttmux 未返回响应");
        }

        var response = JsonSerializer.Deserialize<TtmuxResponse>(line, JsonOptions)
            ?? throw new TtmuxException("ttmux 响应无法解析");

        if (response.Error is not null)
        {
            throw new TtmuxException(
                $"ttmux 错误 [{response.Error.Code}]：{response.Error.Message}",
                response.Error.Code);
        }

        return response.Result;
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            var r = await CallAsync("ping", null, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return r?.ValueKind == JsonValueKind.String && r.Value.GetString() == "pong";
        }
        catch
        {
            return false;
        }
    }
}

public sealed record LaunchResult(bool Success, string? WorkspaceName, string? Message, bool Unconfirmed = false)
{
    public static LaunchResult Ok(string workspaceName) => new(true, workspaceName, null);

    public static LaunchResult Fail(string message) => new(false, null, message);
}

/// <summary>
/// 拉起 ttmux 并关联远端 Claude 会话。
///
/// 双层 tmux：本地 ttmux 管窗口布局，远端 tmux 管会话持久化。
/// 断线重连后会 attach 回原会话，Claude 上下文不丢。已有 pane 只附着，不向其中输入或重启进程。
/// </summary>
public sealed class TtmuxLauncher(
    string? ttmuxPath = null,
    TtmuxPipeClient? client = null,
    ProcessRunner? runner = null,
    Func<Workspace, string, CancellationToken, Task<bool>>? verifyAttachment = null)
{
    private readonly TtmuxPipeClient _client = client ?? new TtmuxPipeClient();
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();
    // Keep the last challenge, not a connection status: every success requires a fresh remote check.
    private static readonly ConcurrentDictionary<(string Host, string Window), string> ClientChallenges = new();
    private static readonly SemaphoreSlim StartupGate = new(1, 1);

    public string? TtmuxPath { get; } = ttmuxPath ?? ToolLocator.FindTtmux();

    /// <summary>只生成启动上下文，不保存或校验同步目录，也不修改工作区配置。</summary>
    public static Workspace PrepareClaudeLaunch(
        Workspace source, string sessionId, ClaudeSessionInfo? session = null)
    {
        var id = sessionId.Trim();
        var matchingSession = session is not null &&
            string.Equals(session.Id, id, StringComparison.OrdinalIgnoreCase) ? session : null;
        source.ClaudeSessionPaths.TryGetValue(id.ToLowerInvariant(), out var remembered);
        if (remembered is not null && !string.Equals(remembered.SshHost, source.SshHost, StringComparison.OrdinalIgnoreCase))
        {
            remembered = null;
        }

        var sameConfiguredSession = !source.SessionPathsPending && id.Length > 0 &&
            string.Equals(id, source.ClaudeSessionId.Trim(), StringComparison.OrdinalIgnoreCase);
        var rememberedDirectory = remembered is null ? null :
            string.IsNullOrWhiteSpace(remembered.ClaudeWorkingDir) ? remembered.RemotePath :
            $"{remembered.RemotePath.TrimEnd('/')}/{remembered.ClaudeWorkingDir.Trim('/')}";
        var directory = matchingSession?.WorkingDirectory?.Trim();
        if (WorkspacePathMigration.IsClaudeUk(source.ClaudeCommand) && directory is not null &&
            directory != "/workspace" && !directory.StartsWith("/workspace/", StringComparison.Ordinal))
        {
            // Paths outside the shared mount exist only inside the container.
            directory = null;
        }
        // 受控主机的容器把宿主机工作区挂载为 /workspace；不能把容器路径当成宿主机路径。
        if (WorkspacePathMigration.UsesManagedRuntime(source) && directory is not null &&
            (directory == "/workspace" || directory.StartsWith("/workspace/", StringComparison.Ordinal)))
        {
            directory = WorkspacePathMigration.ManagedRootFor(source) is { } mount
                ? mount + directory["/workspace".Length..] : null;
        }
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = rememberedDirectory ?? (sameConfiguredSession ? source.EffectiveClaudePath : null);
        }
        if (string.IsNullOrWhiteSpace(directory)) { directory = source.RemoteRootPath.Trim(); }

        var syncDirectory = rememberedDirectory ?? (sameConfiguredSession ? source.EffectiveClaudePath : null);
        var local = syncDirectory is not null &&
            string.Equals(syncDirectory.TrimEnd('/'), directory.TrimEnd('/'), StringComparison.Ordinal)
            ? remembered?.LocalPath ?? source.LocalPath : string.Empty;
        return new Workspace
        {
            Id = source.Id, Name = source.Name, SshHost = source.SshHost,
            SshUser = source.SshUser, SshPort = source.SshPort,
            ClaudeCommand = source.ClaudeCommand, ClaudeSessionId = id,
            LocalPath = local, RemotePath = directory,
            TtmuxWorkspace = source.TtmuxWorkspace,
            RemoteSessionId = id.Length == 0 && !source.SessionPathsPending ? source.RemoteSessionId : string.Empty,
        };
    }

    public Task<LaunchResult> OpenClaudeAsync(
        Workspace ws,
        CancellationToken ct = default) =>
        OpenClaudeAsync(ws, sessionTopic: null, localCwd: null, ct);

    public async Task<LaunchResult> OpenClaudeAsync(
        Workspace ws,
        string? sessionTopic,
        string? localCwd,
        CancellationToken ct = default)
    {
        // 现有实例只通过 IPC 接收新任务，不因一次 ping 超时就重复拉起 exe。
        if (await EnsureTtmuxReadyAsync(ct).ConfigureAwait(false) is { } error)
        {
            return LaunchResult.Fail(error);
        }

        var wsName = ClaudeWorkspaceName(ws);
        var token = Guid.NewGuid().ToString("N");
        var command = BuildRemoteCommand(ws, token);
        // null 表示沿用工作区目录；空字符串是调用方明确要求不显示关联目录。
        var launchCwd = localCwd is null ? ws.LocalPath : localCwd.Trim();
        if (!Directory.Exists(launchCwd)) { launchCwd = string.Empty; }
        var launchTopic = string.IsNullOrWhiteSpace(sessionTopic)
            ? null
            : sessionTopic.Trim();

        // Claude commands must target a named workspace, never the focused pane.
        try
        {
            var response = await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = launchCwd,
                workspaceDirectory = ws.EffectiveClaudePath,
                claudeSessionId = ws.ClaudeSessionId,
                topic = launchTopic,
                cmd = command,
            }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

            if (GetCommandWarning(response) is { } warning)
            {
                // 已知 ID 的工作区只属于该会话；同步目录变化不能迫使已有 SSH 退出重连。
                if (!string.IsNullOrWhiteSpace(ws.ClaudeSessionId) &&
                    warning.Contains("当前终端已连接远端", StringComparison.Ordinal))
                {
                    await TrySelectWorkspaceAsync(wsName, ct).ConfigureAwait(false);
                    if (response is { ValueKind: JsonValueKind.Object } reused &&
                        reused.TryGetProperty("clientToken", out var challenge) && challenge.ValueKind == JsonValueKind.String &&
                        Guid.TryParseExact(challenge.GetString(), "N", out var clientToken))
                    {
                        return await ConfirmAsync(ws, wsName, clientToken.ToString("N"), ct).ConfigureAwait(false);
                    }
                    return ClientChallenges.TryGetValue((ws.SshHost, wsName), out var previous)
                        ? await ConfirmAsync(ws, wsName, previous, ct).ConfigureAwait(false)
                        : Pending(wsName);
                }
                return LaunchResult.Fail($"ttmux 未发送远端 Claude 命令：{warning}");
            }

            if (response is { ValueKind: JsonValueKind.Object } ack && ack.TryGetProperty("delivered", out var delivered)
                && delivered.ValueKind == JsonValueKind.False) { return LaunchResult.Fail("ttmux 未发送启动命令。"); }
            ClientChallenges[(ws.SshHost, wsName)] = token;
            await TrySelectWorkspaceAsync(wsName, ct).ConfigureAwait(false);
            return await ConfirmAsync(ws, wsName, token, ct).ConfigureAwait(false);
        }
        catch (TtmuxException ex) when (IsMethodMissing(ex))
        {
            // send_keys targets the focused pane; never send a launch command into an unknown terminal.
            return LaunchResult.Fail("此 ttmux 不支持定向启动。为避免向其他终端发送命令，请升级 ttmux；未更改远端会话。");
        }
        catch (TtmuxException ex)
        {
            return LaunchResult.Fail(ex.Message);
        }
    }

    /// <summary>打开远端终端（不启动 Claude）。</summary>
    public async Task<LaunchResult> OpenRemoteShellAsync(
        Workspace ws,
        CancellationToken ct = default)
    {
        if (await EnsureTtmuxReadyAsync(ct).ConfigureAwait(false) is { } error)
        {
            return LaunchResult.Fail(error);
        }

        // 远端 Shell 与 Claude 使用同一个实际工作目录。
        var claudeDir = ws.EffectiveClaudePath;
        var remote =
            $"mkdir -p {Q(claudeDir)} && cd {Q(claudeDir)} && exec bash";
        var command = BuildPowerShellSshCommand(ws.SshHost, remote);
        var wsName = $"{ClaudeWorkspaceName(ws)}/shell";

        try
        {
            var response = await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = ws.LocalPath,
                cmd = command,
            }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);

            if (GetCommandWarning(response) is { } warning)
            {
                return LaunchResult.Fail($"ttmux 未发送远端 Shell 命令：{warning}");
            }

            return LaunchResult.Ok(wsName);
        }
        catch (TtmuxException ex) when (IsMethodMissing(ex))
        {
            return await FallbackViaSendKeysAsync(wsName, command, ct).ConfigureAwait(false);
        }
        catch (TtmuxException ex)
        {
            return LaunchResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// 构造远端命令。远端 tmux 保证会话持久化。
    /// 使用启动上下文的远端目录；没有目录时从 SSH 登录用户的 HOME 启动。
    /// </summary>
    private static string RemoteTmuxName(Workspace ws) => string.IsNullOrWhiteSpace(ws.ClaudeSessionId)
            ? SafeTmuxId(ws.EffectiveRemoteSessionId)
            : SafeTmuxId($"serversync-{ws.SshHost}-claude-{SessionScope(ws)}");

    public static string BuildRemoteCommand(Workspace ws, string? token = null)
    {
        var sessionId = RemoteTmuxName(ws);
        var claudeDir = ws.EffectiveClaudePath;
        var quotedDirectory = string.IsNullOrWhiteSpace(claudeDir) ? "\"$HOME\"" : Q(claudeDir);
        var claudeCommand = BuildClaudeLaunchCommand(
            ws.ClaudeCommand, ws.ClaudeSessionId);

        // Keep a tagged parent for exactly the lifetime of this client. tmux can rewrite its own argv/environment.
        string Client(string command) => token is null ? "exec " + command :
            $"exec sh -c {Q(command + "; rc=$?; exit $rc")} {Q("serversync-client:" + token)}";
        var target = Q("=" + sessionId);
        var ensureDirectory = string.IsNullOrWhiteSpace(claudeDir) ? "" : $"mkdir -p {Q(claudeDir)} && ";
        var remote =
            $"if tmux has-session -t {target} 2>/dev/null; then {Client($"tmux attach-session -t {target}")}; " +
            $"else {ensureDirectory}{Client($"tmux new-session -s {Q(sessionId)} -c {quotedDirectory} {Q(claudeCommand)}")}; fi";

        return BuildPowerShellSshCommand(ws.SshHost, remote);
    }

    private static LaunchResult Pending(string name) => new(false, name, "未确认已接回目标远端 tmux；未重复发送命令。", Unconfirmed: true);

    private async Task<LaunchResult> ConfirmAsync(Workspace ws, string name, string token, CancellationToken ct)
    {
        bool verified;
        if (verifyAttachment is not null) { verified = await verifyAttachment(ws, token, ct).ConfigureAwait(false); }
        else
        {
            var ssh = ToolLocator.FindSsh();
            if (ssh is null) { return Pending(name); }
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(12));
                var check = await _runner.RunAsync(ssh, ["-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=4", "--", ws.SshHost,
                    AttachmentProbe(RemoteTmuxName(ws), token, ws.ClaudeSessionId)], ct: budget.Token).ConfigureAwait(false);
                verified = check.Success && check.StdOut.Trim() == "attached:" + token;
            }
            catch (Exception e) when (e is ProcessException or TimeoutException || e is OperationCanceledException && !ct.IsCancellationRequested)
            { return Pending(name); }
        }
        if (!verified) { return Pending(name); }
        return new(true, name, "已连接到目标远端 tmux");
    }

    // Match the parent of an attached client of the exact session. Return only the challenge response.
    internal static string AttachmentProbe(string target, string token, string? sessionId = null)
    {
        var checkSession = Guid.TryParseExact(sessionId, "D", out var uuid)
            ? $"if [ \"$s\" != {Q(target)} ]; then case \"$(printf %s \"$s\" | tr A-F a-f)\" in *--{uuid:D}) ;; *) continue;; esac; fi; "
            : $"[ \"$s\" = {Q(target)} ] || continue; ";
        return "n=0; while [ $n -lt 8 ]; do " +
        "tmux list-clients -F '#{session_name} #{client_pid}' 2>/dev/null | " +
        "while IFS= read -r row; do s=${row% *}; p=${row##* }; " + checkSession +
        "case $p in ''|*[!0-9]*) continue;; esac; " +
        "parent=$(ps -o ppid= -p \"$p\" 2>/dev/null | tr -d ' '); " +
        "case $parent in ''|*[!0-9]*) continue;; esac; " +
        $"if grep -Fzxq -- {Q("serversync-client:" + token)} \"/proc/$parent/cmdline\" 2>/dev/null; then " +
        $"printf '%s\\n' {Q("attached:" + token)}; exit 0; fi; done | grep -Fx {Q("attached:" + token)} && exit 0; " +
        "n=$((n+1)); sleep 0.5; done; exit 1";
    }

    /// <summary>tmux 会话名只允许字母数字与 - _，其余替换。</summary>
    public static string SafeTmuxId(string raw)
    {
        var chars = raw.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray();

        var cleaned = string.Join('-', new string(chars)
            .Split('-', StringSplitOptions.RemoveEmptyEntries));

        return cleaned.Length == 0 ? "claude" : cleaned;
    }

    /// <summary>历史会话按主机与 ID 独立；未指定 ID 的新会话才按工作目录区分。</summary>
    internal static string ClaudeWorkspaceName(Workspace ws) =>
        $"{ws.EffectiveTtmuxWorkspace}/claude-{SessionScope(ws)}";

    private static string SessionScope(Workspace ws) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{ws.SshHost}\n{(string.IsNullOrWhiteSpace(ws.ClaudeSessionId) ? ws.EffectiveClaudePath : ws.ClaudeSessionId.Trim().ToLowerInvariant())}")))
        [..12].ToLowerInvariant();

    /// <summary>POSIX shell 单引号转义。</summary>
    public static string Q(string value) =>
        "'" + value.Replace("'", @"'\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// 构造远端 Claude 启动命令。
    /// 受控主机需要通过 run-managed-claude 才能进入已登录的容器；
    /// 普通主机没有该包装器时直接执行 Claude。
    /// </summary>
    internal static string BuildClaudeLaunchCommand(
        string claudeCommand,
        string? claudeSessionId = null)
    {
        var resume = string.IsNullOrWhiteSpace(claudeSessionId)
            ? string.Empty
            : $" --resume {Q(claudeSessionId.Trim())}";

        // 受控主机的 claude-managed 是远端主机上的受控容器入口脚本，不能在容器内
        // 直接查找同名命令，也不能绕过它改用裸 claude。
        if (string.Equals(claudeCommand.Trim(), "claude-managed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(claudeCommand.Trim(), "/usr/local/bin/claude-managed", StringComparison.OrdinalIgnoreCase))
        {
            return
                "if test -x /usr/local/bin/claude-managed; then " +
                $"exec /usr/local/bin/claude-managed{resume}; " +
                "else echo '未找到 受控主机的 claude-managed 入口' >&2; exit 127; fi";
        }

        var command = Q(claudeCommand);
        if (WorkspacePathMigration.IsClaudeUk(claudeCommand))
        {
            return $"exec {Q(claudeCommand.Trim())}{resume}";
        }

        return
            "if test -x /usr/local/bin/run-managed-claude; then " +
            "if command -v sudo >/dev/null 2>&1; then " +
            $"exec sudo -n /usr/local/bin/run-managed-claude {command}{resume}; " +
            "else echo 'Claude runtime wrapper requires sudo' >&2; exit 78; fi; " +
            $"else exec {command}{resume}; fi";
    }

    private async Task TrySelectWorkspaceAsync(string wsName, CancellationToken ct)
    {
        try
        {
            await _client.CallAsync(
                "select_workspace", new { name = wsName },
                TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TtmuxException)
        {
            // select_workspace 未实现时不致命：run_workspace 通常已激活目标
        }
    }

    private async Task<LaunchResult> FallbackViaSendKeysAsync(
        string wsName, string command, CancellationToken ct)
    {
        // ttmux ≤ v0.7.5 只有 9 个 IPC 方法，没有 run_workspace。
        // 降级用 new_workspace + send_keys，需处理两个时序问题：
        //   1. 复用已存在的 workspace（new_workspace 每次都新建）
        //   2. 新建后 shell 未必立即就绪，send_keys 会打空
        try
        {
            var existed = await WorkspaceExistsAsync(wsName, ct).ConfigureAwait(false);

            if (!existed)
            {
                await _client.CallAsync(
                    "new_workspace", new { name = wsName },
                    TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

                // 等 shell 就绪。ttmux 无"就绪"查询接口，用固定延迟兜底。
                await Task.Delay(WorkspaceReadyDelay, ct).ConfigureAwait(false);
            }

            await TrySelectWorkspaceAsync(wsName, ct).ConfigureAwait(false);

            // 命令已完成远端 POSIX 引用和本地 PowerShell 引用，
            // 空格/单引号都已安全，此处直接写入当前 pane。
            await _client.CallAsync(
                "send_keys", new { keys = command + "\r" },
                TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            var note = existed
                ? "已复用现有 workspace 并发送命令（降级模式）。"
                : "已新建 workspace 并发送命令（降级模式）。";

            return new LaunchResult(true, wsName,
                note + "ttmux 若实现 run_workspace 可获得更可靠的启动。");
        }
        catch (TtmuxException ex)
        {
            return LaunchResult.Fail($"降级启动失败：{ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return LaunchResult.Fail("启动被取消");
        }
    }

    /// <summary>新建 workspace 后等待 shell 就绪的延迟。</summary>
    public static TimeSpan WorkspaceReadyDelay { get; set; } = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// 查询 workspace 是否已存在，避免 new_workspace 重复新建。
    /// list_workspaces 的返回结构未在文档中固定，故做宽容解析。
    /// </summary>
    private async Task<bool> WorkspaceExistsAsync(string wsName, CancellationToken ct)
    {
        try
        {
            var result = await _client.CallAsync(
                "list_workspaces", null, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            return result is not null && ContainsWorkspaceName(result.Value, wsName);
        }
        catch (TtmuxException)
        {
            return false;   // 查不到就当作不存在，退化为新建
        }
    }

    /// <summary>
    /// 在任意 JSON 结构中递归查找 name 字段等于目标值的对象。
    /// 兼容 ttmux 返回数组、对象包裹、或嵌套结构等多种形态。
    /// </summary>
    internal static bool ContainsWorkspaceName(JsonElement element, string wsName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsWorkspaceName(item, wsName))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.NameEquals("name") &&
                        prop.Value.ValueKind == JsonValueKind.String &&
                        string.Equals(prop.Value.GetString(), wsName, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (ContainsWorkspaceName(prop.Value, wsName))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.String:
                return string.Equals(element.GetString(), wsName, StringComparison.Ordinal);

            default:
                return false;
        }
    }

    private static bool IsMethodMissing(TtmuxException ex) =>
        ex.Code == -32601 ||
        ex.Message.Contains("Method not found", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ttmux 的 Windows pane 默认是 PowerShell。
    /// 远端命令内部仍使用 POSIX 单引号，但最外层必须使用 PowerShell 的单引号转义，
    /// 不能把 POSIX 的 '\'' 直接当作 PowerShell 引号。
    /// </summary>
    internal static string BuildPowerShellSshCommand(string host, string remoteCommand) =>
        $"ssh -t {PowerShellQuote(host)} {PowerShellQuote(remoteCommand)}";

    internal static string PowerShellQuote(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>读取 ttmux run_workspace 返回的“命令未发送”告警。</summary>
    internal static string? GetCommandWarning(JsonElement? response)
    {
        if (!response.HasValue || response.Value.ValueKind != JsonValueKind.Object ||
            !response.Value.TryGetProperty("warning", out var warning) ||
            warning.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = warning.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private bool TryStartTtmux()
    {
        if (TtmuxPath is null)
        {
            return false;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = TtmuxPath,
                UseShellExecute = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string?> EnsureTtmuxReadyAsync(CancellationToken ct = default)
    {
        await StartupGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await _client.PingAsync(ct).ConfigureAwait(false)) { return null; }
            var running = System.Diagnostics.Process.GetProcessesByName("ttmux");
            var alreadyRunning = running.Length > 0;
            foreach (var process in running) { process.Dispose(); }
            if (!alreadyRunning && !TryStartTtmux())
            {
                return TtmuxPath is null
                    ? "未找到 ttmux.exe。请在设置中指定路径，或安装 ttmux。"
                    : "ttmux 启动失败";
            }
            if (await WaitForPipeAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false)) { return null; }
            return alreadyRunning
                ? "ttmux 正在运行，但 IPC 接口暂不可用；未重复启动或关闭现有会话，请检查 ttmux 版本和接口状态"
                : "ttmux 已启动但管道未就绪（15s 超时）";
        }
        finally { StartupGate.Release(); }
    }

    private async Task<bool> WaitForPipeAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            // ttmux 刚启动时 ping 可能已经返回 pong，但工作区服务仍在初始化；
            // 这时直接调用 run_workspace 会一直等不到响应。用同一条工作区查询
            // 验证后端已就绪，再交给上层发送恢复命令。
            if (await IsTtmuxReadyAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            try
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    private async Task<bool> IsTtmuxReadyAsync(CancellationToken ct)
    {
        if (!await _client.PingAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            await _client.CallAsync(
                "list_workspaces", null, TimeSpan.FromSeconds(2), ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (TtmuxException ex) when (IsMethodMissing(ex))
        {
            // 旧版 ttmux 没有 list_workspaces，但 ping 已成功，仍允许走降级路径。
            return true;
        }
        catch (TtmuxException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>打开本地目录（资源管理器）。</summary>
    public void OpenLocalDirectory(Workspace ws)
    {
        if (!Directory.Exists(ws.LocalPath))
        {
            Directory.CreateDirectory(ws.LocalPath);
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{ws.LocalPath}\"",
            UseShellExecute = true,
        });
    }
}
