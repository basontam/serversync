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
/// 断线重连后 `tmux new-session -A` 会 attach 回原会话，Claude 上下文不丢
/// —— 这正是原版 macOS 上 cmux 承担的角色。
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
            await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = ws.LocalPath,
                cmd = command,
            }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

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
            TryStartTtmux();
            await WaitForPipeAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }

        // 远程 Shell 与 Claude 工作目录一致（workspace/claude 子目录）
        var subdir = string.IsNullOrWhiteSpace(ws.ClaudeWorkingDir) ? "claude" : ws.ClaudeWorkingDir.Trim('/');
        var claudeDir = subdir.Length == 0 ? ws.RemotePath : $"{ws.RemotePath.TrimEnd('/')}/{subdir}";
        var remote =
            $"mkdir -p {Q(claudeDir)} && cd {Q(claudeDir)} && exec bash";
        var command = $"ssh -t {Q(ws.SshHost)} {Q(remote)}";
        var wsName = $"{ws.EffectiveTtmuxWorkspace}/shell";

        try
        {
            await _client.CallAsync("run_workspace", new
            {
                name = wsName,
                reuse = true,
                cwd = ws.LocalPath,
                cmd = command,
            }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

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
    /// 默认 `cd <RemotePath>` 启动 claude——BuildDraftsFromSshConfig 已将 RemotePath
    /// 设为 `{remoteRoot}/claude`（默认），即 `workspace/claude` 一体化：既作同步根
    /// 也作 Claude 工作目录。ClaudeWorkingDir 留空避免二次拼接。
    /// 若需 Claude 跑在 RemotePath 之下的子目录（如多项目场景），由工作区编辑
    /// 设 Workspace.ClaudeWorkingDir 单独指定；此时该子目录须**已经**被同步
    /// 下来（建议提前在 Mutagen 会话里建好）。
    /// </summary>
    public static string BuildRemoteCommand(Workspace ws)
    {
        var sessionId = SafeTmuxId(
            string.IsNullOrWhiteSpace(ws.RemoteSessionId) ? ws.Name : ws.RemoteSessionId);

        // 多项目场景：ClaudeWorkingDir 非空 → 在 RemotePath 下的子目录里启动
        var subdir = string.IsNullOrWhiteSpace(ws.ClaudeWorkingDir)
            ? null
            : ws.ClaudeWorkingDir.Trim('/');
        var hasSubdir = subdir is { Length: > 0 };
        var claudeDir = hasSubdir
            ? $"{ws.RemotePath.TrimEnd('/')}/{subdir}"
            : ws.RemotePath;

        var tmuxCwd = hasSubdir ? $"-c {Q(claudeDir)} " : string.Empty;
        var runCommand =
            $"exec tmux new-session -A -s {Q(sessionId)} {tmuxCwd}{Q(ws.ClaudeCommand)}";

        var remote =
            hasSubdir
                ? $"mkdir -p {Q(claudeDir)} && {runCommand}"
                : runCommand;

        return $"ssh -t {Q(ws.SshHost)} {Q(remote)}";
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

            // 命令已在 BuildRemoteCommand 里完成 POSIX 引用，
            // 空格/中文/单引号都已安全，此处直接原样送入即可。
            await _client.CallAsync(
                "send_keys", new { keys = command + "\n" },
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
            if (await _client.PingAsync(ct).ConfigureAwait(false))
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
