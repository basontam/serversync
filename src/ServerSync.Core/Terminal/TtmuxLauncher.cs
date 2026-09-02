using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
/// 协议：\\.\pipe\ttmux，每条消息一行 JSON（行分隔），见规格 §7.1。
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

        await pipe.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
        await pipe.FlushAsync(linked.Token).ConfigureAwait(false);

        // 按行读取响应
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        var line = await reader.ReadLineAsync(linked.Token).ConfigureAwait(false);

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

public sealed record LaunchResult(bool Success, string? WorkspaceName, string? Message)
{
    public static LaunchResult Ok(string workspaceName) => new(true, workspaceName, null);

    public static LaunchResult Fail(string message) => new(false, null, message);
}

/// <summary>
/// 拉起 ttmux 并关联远端 Claude 会话。
///
/// 双层 tmux：本地 ttmux 管窗口布局，远端 tmux 管会话持久化。
/// 断线重连后会 attach 回原会话，Claude 上下文不丢；如果原会话只剩 shell，
/// 则在同一个远端 tmux 会话里重新执行当前选择的 Claude 恢复命令。
/// </summary>
public sealed class TtmuxLauncher(
    string? ttmuxPath = null,
    TtmuxPipeClient? client = null,
    ProcessRunner? runner = null)
{
    private readonly TtmuxPipeClient _client = client ?? new TtmuxPipeClient();
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    public string? TtmuxPath { get; } = ttmuxPath ?? ToolLocator.FindTtmux();

    public async Task<LaunchResult> OpenClaudeAsync(
        Workspace ws,
        CancellationToken ct = default)
    {
        if (TtmuxPath is null)
        {
            return LaunchResult.Fail(
                "未找到 ttmux.exe。请在设置中指定路径，或安装 ttmux。");
        }

        // 1. 确保 ttmux 在运行
        if (!await _client.PingAsync(ct).ConfigureAwait(false))
        {
            if (!TryStartTtmux())
            {
                return LaunchResult.Fail("ttmux 启动失败");
            }

            if (!await WaitForPipeAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false))
            {
                return LaunchResult.Fail("ttmux 已启动但管道未就绪（15s 超时）");
            }
        }

        var wsName = ws.EffectiveTtmuxWorkspace;
        var command = BuildRemoteCommand(ws);

        // 2. 优先用 run_workspace —— 直接在 shell 执行命令，绕开按键模拟。
        //    ttmux 侧若未实现该方法，降级为 new_workspace + send_keys。
        try
        {
            var response = await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = ws.LocalPath,
                cmd = command,
            }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

            if (GetCommandWarning(response) is { } warning)
            {
                return LaunchResult.Fail($"ttmux 未发送远端 Claude 命令：{warning}");
            }

            await TrySelectWorkspaceAsync(wsName, ct).ConfigureAwait(false);
            return LaunchResult.Ok(wsName);
        }
        catch (TtmuxException ex) when (IsMethodMissing(ex))
        {
            // 降级路径：按键模拟。路径含空格/引号/中文时可能出错。
            return await FallbackViaSendKeysAsync(wsName, command, ct).ConfigureAwait(false);
        }
    }

    /// <summary>打开远端终端（不启动 Claude）。</summary>
    public async Task<LaunchResult> OpenRemoteShellAsync(
        Workspace ws,
        CancellationToken ct = default)
    {
        if (TtmuxPath is null)
        {
            return LaunchResult.Fail("未找到 ttmux.exe");
        }

        if (!await _client.PingAsync(ct).ConfigureAwait(false))
        {
            if (!TryStartTtmux())
            {
                return LaunchResult.Fail("ttmux 启动失败");
            }

            if (!await WaitForPipeAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false))
            {
                return LaunchResult.Fail("ttmux 已启动但管道未就绪（15s 超时）");
            }
        }

        // 远端 Shell 与 Claude 使用同一个实际工作目录。
        var claudeDir = ws.EffectiveClaudePath;
        var remote =
            $"mkdir -p {Q(claudeDir)} && cd {Q(claudeDir)} && exec bash";
        var command = BuildPowerShellSshCommand(ws.SshHost, remote);
        var wsName = $"{ws.EffectiveTtmuxWorkspace}/shell";

        try
        {
            var response = await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = ws.LocalPath,
                cmd = command,
            }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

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
    /// RemotePath 是同步根和 Claude 工作目录；如果显式配置 ClaudeWorkingDir，
    /// 才会在其下创建/进入子目录。
    /// 若需 Claude 跑在 RemotePath 之下的子目录（如多项目场景），由工作区编辑
    /// 设 Workspace.ClaudeWorkingDir 单独指定；此时该子目录须**已经**被同步
    /// 下来（建议提前在 Mutagen 会话里建好）。
    /// </summary>
    public static string BuildRemoteCommand(Workspace ws)
    {
        var sessionId = SafeTmuxId(
            string.IsNullOrWhiteSpace(ws.RemoteSessionId) ? ws.Name : ws.RemoteSessionId);

        var claudeDir = ws.EffectiveClaudePath;
        var claudeCommand = BuildClaudeLaunchCommand(
            ws.ClaudeCommand, ws.ClaudeSessionId);

        // `tmux new-session -A ... <command>` 在会话已存在时会直接 attach，
        // 完全忽略 <command>。这会导致旧会话只剩 shell 时，点击“恢复”看似
        // 成功但 Claude 根本没有被重新启动。仅在 pane 确实是 shell 时发送
        // 当前命令；若 Claude/容器仍在运行则只 attach，避免中断远端会话。
        var relaunchCommand = $"cd {Q(claudeDir)} && {claudeCommand}";
        var runCommand =
            $"if tmux has-session -t {Q(sessionId)} 2>/dev/null; then " +
            $"pane=$(tmux display-message -p -t {Q(sessionId)} '#{{pane_id}}|#{{pane_current_command}}'); " +
            "paneId=${pane%%|*}; paneCommand=${pane#*|}; " +
            "case \"$paneCommand\" in " +
            "bash|sh|dash|zsh|fish|pwsh|powershell|cmd|cmd.exe) " +
            $"tmux send-keys -t \"$paneId\" {Q(relaunchCommand)} C-m ;; " +
            "esac; " +
            $"exec tmux attach-session -t {Q(sessionId)}; " +
            "else " +
            $"exec tmux new-session -s {Q(sessionId)} -c {Q(claudeDir)} {Q(claudeCommand)}; fi";

        var remote = $"mkdir -p {Q(claudeDir)} && {runCommand}";

        return BuildPowerShellSshCommand(ws.SshHost, remote);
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

    /// <summary>POSIX shell 单引号转义。</summary>
    public static string Q(string value) =>
        "'" + value.Replace("'", @"'\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// 构造远端 Claude 启动命令。
    /// managed-example 等受控主机需要通过 run-managed-claude 才能进入已登录的容器；
    /// 普通主机没有该包装器时直接执行 Claude。
    /// </summary>
    internal static string BuildClaudeLaunchCommand(
        string claudeCommand,
        string? claudeSessionId = null)
    {
        var resume = string.IsNullOrWhiteSpace(claudeSessionId)
            ? string.Empty
            : $" --resume {Q(claudeSessionId.Trim())}";

        // managed-example 的 claude-managed 是远端主机上的受控容器入口脚本，不能在容器内
        // 直接查找同名命令，也不能绕过它改用裸 claude。
        if (string.Equals(claudeCommand.Trim(), "claude-managed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(claudeCommand.Trim(), "/usr/local/bin/claude-managed", StringComparison.OrdinalIgnoreCase))
        {
            return
                "if test -x /usr/local/bin/claude-managed; then " +
                $"exec /usr/local/bin/claude-managed{resume}; " +
                "else echo '未找到 managed-example 的 claude-managed 入口' >&2; exit 127; fi";
        }

        var command = Q(claudeCommand);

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
        ex.Message.Contains("Method not found", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase);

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
            };
            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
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
