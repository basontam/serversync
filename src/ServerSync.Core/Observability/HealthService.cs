using System.Text.Json;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;

namespace ServerSync.Core.Observability;

/// <summary>单项体检结果，对应原版 statusDetails 的四行明细。</summary>
public sealed record HealthCheckItem(
    string Name,
    bool Ok,
    string Detail)
{
    /// <summary>原版用 symbolName 信号灯，Windows 版用文本符号。</summary>
    public string Symbol => Ok ? "●" : "○";

    public string Brush => Ok ? "#1D9E75" : "#B4B2A9";
}

/// <summary>整体健康度，语义对齐原版 ConnectionHealth（healthy/warning/unavailable）。</summary>
public enum ConnectionHealth
{
    Unknown,
    Healthy,
    Warning,
    Unavailable,
}

/// <summary>工作区体检结果，对应原版 ClaudeStatus 结构。</summary>
public sealed record WorkspaceHealth(
    bool SshOk,
    bool RemoteDirectoryExists,
    string AuthOutput,
    string AuthSummary,
    ConnectionHealth Health,
    IReadOnlyList<HealthCheckItem> Items)
{
    public string Label => Health switch
    {
        ConnectionHealth.Healthy => "就绪",
        ConnectionHealth.Warning => "需关注",
        ConnectionHealth.Unavailable => "不可用",
        _ => "未检查",
    };
}

/// <summary>检查结果按实际连接目标保存；会话切换和本地目录变化不使其失效。</summary>
public sealed record SavedConnectionCheck(DateTimeOffset CheckedAt, WorkspaceHealth Health)
{
    public static string EndpointKey(Workspace ws)
    {
        var key = JsonSerializer.Serialize(new
        {
            ws.Id,
            Host = ws.SshHost.Trim(),
            ws.SshUser,
            ws.SshPort,
            Directory = HealthService.DirectoryToCheck(ws)?.TrimEnd('/'),
            Command = ws.ClaudeCommand.Trim(),
        });
        return string.IsNullOrWhiteSpace(ws.RemoteClaudeConfigDir)
            ? key : key + "\n" + ws.RemoteClaudeConfigDir.Trim();
    }
}

/// <summary>
/// 工作区健康体检。命令与判定逻辑逐条对齐原版 ClaudeStatusService：
///   1. SSH 连通：ssh host "echo ok"（BatchMode）
///   2. 远端目录：ssh host "test -d '<path>'"
///   3. Claude 登录：ssh host "'<cmd>' auth status"
/// 原版还有第 4 项 UK 出口 IP —— 已按决策配置化为 CustomCommand，不再硬编码。
/// </summary>
public sealed class HealthService(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    // While a new session is unbound, RemotePath still belongs to the previous session.
    public static string? DirectoryToCheck(Workspace ws) =>
        ws.SessionPathsPending || string.IsNullOrWhiteSpace(ws.RemotePath) ? null : ws.EffectiveClaudePath;

    public async Task<WorkspaceHealth> CheckAsync(
        Workspace ws,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh();

        if (ssh is null)
        {
            return new WorkspaceHealth(
                false, false, "", "Unavailable", ConnectionHealth.Unavailable,
                [new HealthCheckItem("SSH 连接", false, "未找到 ssh.exe")]);
        }

        // 三项检查仍并行调度，但 ProcessRunner 会把 ssh.exe 调用逐个排队，
        // 避免启动体检时和扫描/会话探测叠加远端压力。
        var sshTask = RunSsh(ssh, ws, "echo ok", TimeSpan.FromSeconds(10), ct);
        var directory = DirectoryToCheck(ws);
        var dirTask = directory is null ? Task.FromResult<ProcessResult?>(null) : RunSsh(
            ssh, ws,
            $"test -d {RemoteScanner.RemotePathExpression(directory)}",
            TimeSpan.FromSeconds(10), ct);
        var authTask = RunSsh(
            ssh, ws,
            BuildClaudeAuthCommand(ws),
            TimeSpan.FromSeconds(20), ct);

        await Task.WhenAll(sshTask, dirTask, authTask).ConfigureAwait(false);

        var sshResult = sshTask.Result;
        var dirResult = dirTask.Result;
        var authResult = authTask.Result;

        // 判定逐条对齐原版 check()：
        var sshOk = sshResult is { Success: true, StdOut: "ok" };
        var dirOk = dirResult is { Success: true };
        var offline = !string.IsNullOrWhiteSpace(ws.RemoteClaudeConfigDir) || WorkspacePathMigration.IsClaudeUk(ws.ClaudeCommand);
        var authOutput = offline ? "" : authResult?.Combined ?? "";
        var (authLooksOk, authSummary) = offline
            ? CachedOAuthStatus(authResult is { Success: true } ? authResult.StdOut : "")
            : (authResult is { Success: true } && ContainsLoggedIn(authOutput, "true"), ClaudeAuthSummary(authOutput));
        // 原版 ukExitIP 一项恒为空（我们不做），故 health 判定不含它
        var health = sshOk && (directory is null || dirOk) && authLooksOk
            ? ConnectionHealth.Healthy
            : sshOk ? ConnectionHealth.Warning : ConnectionHealth.Unavailable;

        var items = new List<HealthCheckItem>
        {
            new("SSH 连接", sshOk, sshOk ? ws.SshHost : "不可达"),
        };
        if (directory is not null)
            items.Add(new("远端目录", sshOk && dirOk, !sshOk ? "未检查" : dirOk ? directory : $"缺失 {directory}"));
        items.Add(new("Claude 登录", authLooksOk, authSummary));

        return new WorkspaceHealth(sshOk, dirOk, authOutput, authSummary, health, items);
    }

    /// <summary>
    /// Claude 登录摘要。语义逐字对齐原版 claudeAuthSummary：
    ///   含 "loggedIn": true  → JSON 解析 subscriptionType（非空则 capitalized 括注）
    ///   含 "loggedIn": false → "Not logged in"
    ///   其他               → "Unavailable"
    /// 增强点：原版只匹配带空格的 "loggedIn": true，此处空格有无都认（JSON 序列化两种形式都常见）。
    /// </summary>
    public static string ClaudeAuthSummary(string output)
    {
        if (!ContainsLoggedIn(output, "true"))
        {
            if (ContainsLoggedIn(output, "false"))
            {
                return "Not logged in";
            }

            return "Unavailable";
        }

        // 原版对整个 output 做 JSONSerialization；远端输出可能带前缀，
        // 此处提取首个 JSON 对象再解析（比原版更稳，语义一致）
        var json = ExtractFirstJson(output);
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("subscriptionType", out var sub) &&
                    sub.ValueKind == JsonValueKind.String)
                {
                    var value = sub.GetString();
                    if (!string.IsNullOrEmpty(value))
                    {
                        // 原版 .capitalized：首字母大写
                        return $"Logged in ({char.ToUpperInvariant(value[0])}{value[1..]})";
                    }
                }
            }
            catch (JsonException)
            {
                // 解析失败按原版兜底返回 "Logged in"
            }
        }

        return "Logged in";
    }

    /// <summary>匹配 "loggedIn": true / "loggedIn":true 两种形式。</summary>
    private static bool ContainsLoggedIn(string output, string literal) =>
        output.Contains($"\"loggedIn\": {literal}", StringComparison.Ordinal) ||
        output.Contains($"\"loggedIn\":{literal}", StringComparison.Ordinal);

    /// <summary>
    /// 构造 Claude 登录检查命令。
    ///
    /// 常规主机直接执行 Claude；受控主机使用 claude-managed 对应的受控容器入口，
    /// 才能读取容器内保存的登录凭据。包装器不存在时仍保留普通主机的直接执行路径。
    /// </summary>
    internal static string BuildClaudeAuthCommand(Workspace ws)
    {
        if (!string.IsNullOrWhiteSpace(ws.RemoteClaudeConfigDir))
        {
            var dir = ws.RemoteClaudeConfigDir.Trim();
            if (!dir.StartsWith('/')) { return "echo invalid-path"; }
            return "if command -v python3 >/dev/null 2>&1; then exec python3 -I -c " +
                RemoteScanner.ShellQuote(CachedOAuthProbe.Replace("\r\n", "\n")) + " " +
                RemoteScanner.ShellQuote(dir) + "; else echo no-python; fi";
        }

        if (WorkspacePathMigration.IsClaudeUk(ws.ClaudeCommand)) { return "echo invalid-path"; }
        if (string.Equals(ws.ClaudeCommand.Trim(), "claude-managed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ws.ClaudeCommand.Trim(), "/usr/local/bin/claude-managed", StringComparison.OrdinalIgnoreCase))
        {
            // claude-managed 本身只是把参数转交给 run-managed-claude；健康检查使用
            // 无交互 sudo 直接调用同一包装器，避免把快捷命令误当成容器内命令。
            return
                "if test -x /usr/local/bin/claude-managed; then " +
                "if command -v sudo >/dev/null 2>&1; then " +
                "sudo -n /usr/local/bin/run-managed-claude claude auth status; " +
                "else echo 'Claude runtime wrapper requires sudo' >&2; exit 78; fi; " +
                "else echo '未找到 受控主机的 claude-managed 入口' >&2; exit 127; fi";
        }

        var command = RemoteScanner.ShellQuote(ws.ClaudeCommand);
        return
            "if test -x /usr/local/bin/run-managed-claude; then " +
            "if command -v sudo >/dev/null 2>&1; then " +
            $"sudo -n /usr/local/bin/run-managed-claude {command} auth status; " +
            "else echo 'Claude runtime wrapper requires sudo' >&2; exit 78; fi; " +
            $"else {command} auth status; fi";
    }

    // Only a fixed status string leaves the remote host.
    private const string CachedOAuthProbe = """
        import json, math, pathlib, sys, time

        def status(directory):
            try:
                with (directory / ".credentials.json").open(encoding="utf-8") as f:
                    data = json.load(f)
            except FileNotFoundError:
                return "missing"
            except OSError:
                return "unreadable"
            except ValueError:
                return "invalid"
            oauth = data.get("claudeAiOauth") if isinstance(data, dict) else None
            if not isinstance(oauth, dict) or not isinstance(oauth.get("accessToken"), str) or not oauth["accessToken"].strip():
                return "no-oauth"
            expires = oauth.get("expiresAt")
            if type(expires) not in (int, float) or not math.isfinite(expires) or expires <= 0:
                return "unknown-expiry"
            if expires > time.time() * 1000:
                return "current"
            return "refresh-needed" if oauth.get("refreshToken") else "expired"

        print(status(pathlib.Path(sys.argv[1])))
        """;

    internal static (bool Ok, string Detail) CachedOAuthStatus(string status) => status.Trim() switch
    {
        "current" => (true, "已找到有效期内的 OAuth 登录记录（离线检查）"),
        "refresh-needed" => (false, "OAuth 登录记录已到期，需刷新（离线检查）"),
        "expired" => (false, "OAuth 登录记录已过期（离线检查）"),
        "unknown-expiry" => (false, "已找到 OAuth 登录记录，有效期未知"),
        "missing" or "no-oauth" => (false, "指定目录中没有 OAuth 登录记录"),
        "unreadable" => (false, "SSH 用户无法读取 OAuth 登录记录"),
        "invalid" => (false, "OAuth 登录记录格式无效"),
        "invalid-path" => (false, "OAuth 配置目录需使用远端绝对路径"),
        "no-python" => (false, "远端缺少离线检查所需的 Python 3"),
        _ => (false, "远端 OAuth 离线检查未完成"),
    };

    /// <summary>提取文本中首个配平的 { ... } 块。</summary>
    public static string? ExtractFirstJson(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return text[start..(i + 1)];
                    }

                    break;
            }
        }

        return null;
    }

    private async Task<ProcessResult?> RunSsh(
        string ssh, Workspace ws, string remoteCommand, TimeSpan timeout, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=8",
            "-o", "ServerAliveInterval=30",
            ws.SshHost,
            remoteCommand,
        };

        try
        {
            return await _runner.RunAsync(ssh, args, timeout, ct: ct)
                .ConfigureAwait(false);
        }
        catch (ProcessException)
        {
            return null;
        }
    }
}

/// <summary>
/// 远端子目录浏览。命令逐字对齐原版 remoteProjectDirectories：
///   find &lt;root&gt; -mindepth 1 -maxdepth 1 -type d -exec basename {} \; | sort
/// 原版用于下载前的目标选择（remotePath = 根 + 选中名）；
/// Windows 版在工作区页提供"扫描远端子目录 → 设为 RemotePath"，同样基于该列表。
/// </summary>
public sealed class RemoteDirectoryBrowser(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    public async Task<List<string>> ListAsync(
        Workspace ws,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        // 原版用 -exec basename {} \;，与 -printf '%f\n' 等价且兼容性更好
        var cmd =
            $"find {RemoteScanner.RemotePathExpression(ws.RemotePath)} " +
            "-mindepth 1 -maxdepth 1 -type d -exec basename {} \\; | sort";

        var r = await _runner.RunAsync(
            ssh, ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ws.SshHost, cmd],
            TimeSpan.FromSeconds(20), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException(
                $"列远端子目录失败：{r.Combined}", r);
        }

        // 对齐原版：按行拆分，去空白行
        return r.StdOut.Split('\n')
            .Select(x => x.Trim().TrimEnd('\r'))
            .Where(x => x.Length > 0)
            .ToList();
    }

    /// <summary>创建工作区实际使用的远端目录，不移动旧目录中的已有数据。</summary>
    public async Task EnsurePathAsync(
        Workspace ws,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var command = BuildEnsurePathCommand(ws);
        var r = await _runner.RunAsync(
            ssh, ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ws.SshHost, command],
            TimeSpan.FromSeconds(20), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException($"创建远端工作区失败：{r.Combined}", r);
        }
    }

    /// <summary>生成创建远端工作区目录的安全命令。</summary>
    internal static string BuildEnsurePathCommand(Workspace ws) =>
        $"mkdir -p {RemoteScanner.RemotePathExpression(HealthService.DirectoryToCheck(ws) ?? throw new InvalidOperationException("请先选择远端目录"))}";

    /// <summary>
    /// 在 <paramref name="ws"/>.RemotePath 下创建子目录（项目目录），
    /// 立即作为新 RemotePath 候选供 UI 选择。原 ProjectSubdirs 工作流：
    /// 扫描根 → 选已有 / 输入新名字 → 创建 → 选中新目录。
    /// </summary>
    public async Task CreateSubdirAsync(
        Workspace ws,
        string name,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        // 参数校验委托给静态同步方法 —— 让异常在 async 状态机之前抛出，
        // 便于测试用 `Assert.Throws<ArgumentException>` 捕获（xUnit 不允许 Throws 接收 async lambda）。
        ValidateSubdirName(name);

        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var safe = name.Trim().Replace('/', '-').Replace(' ', '_');
        var target = $"{ws.RemotePath.TrimEnd('/')}/{safe}";
        var cmd = $"mkdir -p {RemoteScanner.RemotePathExpression(target)}";

        var r = await _runner.RunAsync(
            ssh, ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ws.SshHost, cmd],
            TimeSpan.FromSeconds(20), ct: ct).ConfigureAwait(false);

        if (!r.Success)
        {
            throw new ProcessException($"创建远端子目录失败：{r.Combined}", r);
        }
    }

    /// <summary>
    /// 同步参数校验：子目录名非空且仅含 ASCII 字母数字 . _ -（防止 SSH 命令注入）。
    /// 静态+同步便于测试，且让 async 调用方在 await 之前抛出 ArgumentException。
    /// </summary>
    public static void ValidateSubdirName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("子目录名不能为空", nameof(name));
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                throw new ArgumentException(
                    $"子目录名含非法字符 '{c}'，仅允许 ASCII 字母数字 . _ -", nameof(name));
            }
        }
    }
}
