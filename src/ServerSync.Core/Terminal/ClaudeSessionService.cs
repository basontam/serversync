using System.Globalization;
using System.Text.Json;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;

namespace ServerSync.Core.Terminal;

/// <summary>远端 Claude Code 历史会话的轻量信息。</summary>
public sealed record ClaudeSessionInfo(
    string Id,
    DateTimeOffset LastModifiedUtc,
    string? Summary = null,
    string? WorkingDirectory = null)
{
    /// <summary>用于列表显示的短摘要；没有摘要时才回退到提示文本或未命名。</summary>
    public string SummaryText =>
        string.IsNullOrWhiteSpace(Summary)
            ? "未命名会话"
            : Shorten(Summary);

    /// <summary>供工作区选择框显示的会话摘要和更新时间。</summary>
    public string DisplayName =>
        $"{SummaryText}（{LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}）";

    /// <summary>悬停时显示完整摘要、会话 ID 和 Claude 记录的工作目录。</summary>
    public string DetailText =>
        $"摘要：{SummaryText}\n会话 ID：{Id}\n工作目录：{WorkingDirectory ?? "未记录"}\n" +
        $"最后活动：{LastModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

    private static string Shorten(string value)
    {
        var normalized = string.Join(
            " ",
            value.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));

        return normalized.Length <= 80 ? normalized : normalized[..79] + "…";
    }
}

/// <summary>
/// 查询远端 Claude Code 的历史会话。
/// 受控主机必须通过 run-managed-claude 查询，保证读取的是容器内的 HOME，
/// 不会误把宿主机的未登录状态当成 Claude 登录状态。
/// </summary>
public sealed class ClaudeSessionService(ProcessRunner? runner = null)
{
    private const string LegacySessionListCommand =
        "find \"$HOME/.claude/projects\" -type f -name '*.jsonl' " +
        "! -path '*/subagents/*' -printf '%T@\\t%f\\n' 2>/dev/null | " +
        "sort -nr | head -100";

    // Claude Code 当前没有稳定的公开索引文件；ai-title 和 cwd 都记录在会话 JSONL 中。
    // 只扫描最近 100 个文件的前 120 条元数据记录，不把对话正文输出到 SSH。
    private const string SessionMetadataPython = """
import json, pathlib

root = pathlib.Path.home() / ".claude" / "projects"
files = [p for p in root.rglob("*.jsonl") if "subagents" not in p.parts]
files = sorted(files, key=lambda p: p.stat().st_mtime, reverse=True)[:100]
items = []

for path in files:
    try:
        item = {
            "id": path.stem,
            "mtime": path.stat().st_mtime,
            "summary": "",
            "cwd": "",
        }
        first_prompt = ""
        with path.open(encoding="utf-8", errors="ignore") as handle:
            for index, line in enumerate(handle):
                if index >= 120:
                    break
                try:
                    obj = json.loads(line)
                except Exception:
                    continue

                if not item["cwd"] and isinstance(obj.get("cwd"), str):
                    item["cwd"] = obj["cwd"]
                if obj.get("type") == "ai-title" and isinstance(obj.get("aiTitle"), str):
                    item["summary"] = obj["aiTitle"].strip()
                if (not item["summary"] and obj.get("type") == "summary"
                        and isinstance(obj.get("summary"), str)):
                    item["summary"] = obj["summary"].strip()

                if not first_prompt and obj.get("type") == "user":
                    message = obj.get("message")
                    content = message.get("content") if isinstance(message, dict) else None
                    if isinstance(content, str):
                        first_prompt = " ".join(content.split())

        if not item["summary"]:
            item["summary"] = first_prompt[:160]
        item["summary"] = item["summary"][:160]
        items.append(item)
    except Exception:
        continue

for item in sorted(items, key=lambda value: value["mtime"], reverse=True):
    print(json.dumps(item, ensure_ascii=False, separators=(",", ":")))
""";

    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    /// <summary>查询并按最近修改时间倒序返回历史会话。</summary>
    public async Task<IReadOnlyList<ClaudeSessionInfo>> ListAsync(
        Workspace ws,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var result = await _runner.RunAsync(
            ssh,
            ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ws.SshHost,
                BuildListCommand()],
            TimeSpan.FromSeconds(30),
            ct: ct).ConfigureAwait(false);

        if (!result.Success)
        {
            throw new ProcessException($"查询 Claude 历史会话失败：{result.Combined}", result);
        }

        return Parse(result.StdOut);
    }

    /// <summary>
    /// 生成查询命令。存在容器包装器时绝不回退到宿主机；普通主机才直接读取自身 HOME。
    /// </summary>
    internal static string BuildListCommand()
    {
        var metadataCommand =
            "if command -v python3 >/dev/null 2>&1; then " +
            "python3 -c " + RemoteScanner.ShellQuote(SessionMetadataPython) + "; " +
            "else " + LegacySessionListCommand + "; fi";
        var wrapped =
            "sudo -n /usr/local/bin/run-managed-claude sh -lc " +
            RemoteScanner.ShellQuote(metadataCommand);

        return
            "if test -x /usr/local/bin/run-managed-claude; then " +
            "if command -v sudo >/dev/null 2>&1; then " +
            wrapped + "; " +
            "else echo 'Claude runtime wrapper requires sudo' >&2; exit 78; fi; " +
            "else " + metadataCommand + "; fi";
    }

    /// <summary>解析 JSON 元数据输出，并兼容旧版本的时间戳 TSV 输出。</summary>
    public static IReadOnlyList<ClaudeSessionInfo> Parse(string output)
    {
        var sessions = new List<ClaudeSessionInfo>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = line.TrimEnd('\r');
            if (TryParseJson(normalized, out var jsonSession))
            {
                sessions.Add(jsonSession!);
                continue;
            }

            if (TryParseLegacy(normalized, out var legacySession))
            {
                sessions.Add(legacySession!);
            }
        }

        return sessions
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderByDescending(s => s.LastModifiedUtc)
                .ThenByDescending(s => s.HasSummary)
                .First())
            .OrderByDescending(s => s.LastModifiedUtc)
            .ToList();
    }

    /// <summary>
    /// 只按 Claude 自己记录的 cwd 做精确匹配，不用父子目录猜测，避免把同一容器里的会话错绑。
    /// </summary>
    public static ClaudeSessionInfo? FindBestMatch(
        IEnumerable<ClaudeSessionInfo> sessions,
        string? workingDirectory)
    {
        var wanted = NormalizeRemotePath(workingDirectory);
        if (wanted is null)
        {
            return null;
        }

        return sessions
            .Where(session => string.Equals(
                NormalizeRemotePath(session.WorkingDirectory),
                wanted,
                StringComparison.Ordinal))
            .OrderByDescending(session => session.LastModifiedUtc)
            .FirstOrDefault();
    }

    private static bool TryParseJson(string line, out ClaudeSessionInfo? session)
    {
        session = null;

        if (!line.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!TryGetString(root, "id", out var id) ||
                !TryGetTimestamp(root, "mtime", out var modified))
            {
                return false;
            }

            TryGetString(root, "summary", out var summary);
            TryGetString(root, "cwd", out var workingDirectory);
            session = new ClaudeSessionInfo(id!, modified, summary, workingDirectory);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseLegacy(string line, out ClaudeSessionInfo? session)
    {
        session = null;
        var separator = line.IndexOf('\t');
        if (separator <= 0 || separator == line.Length - 1 ||
            !double.TryParse(
                line[..separator],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var unixSeconds))
        {
            return false;
        }

        var fileName = line[(separator + 1)..].Trim();
        if (!fileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var slash = fileName.LastIndexOf('/');
        if (slash >= 0)
        {
            fileName = fileName[(slash + 1)..];
        }

        var id = fileName[..^".jsonl".Length];
        if (id.Length == 0)
        {
            return false;
        }

        try
        {
            session = new ClaudeSessionInfo(
                id,
                DateTimeOffset.FromUnixTimeMilliseconds(
                    checked((long)(unixSeconds * 1000))));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryGetString(
        JsonElement root,
        string propertyName,
        out string? value)
    {
        value = null;
        return root.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String &&
               (value = property.GetString()) is not null;
    }

    private static bool TryGetTimestamp(
        JsonElement root,
        string propertyName,
        out DateTimeOffset value)
    {
        value = default;
        if (!root.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number &&
            property.TryGetDouble(out var unixValue))
        {
            try
            {
                value = unixValue >= 100_000_000_000
                    ? DateTimeOffset.FromUnixTimeMilliseconds(checked((long)unixValue))
                    : DateTimeOffset.FromUnixTimeSeconds(checked((long)unixValue));
                return true;
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
            {
                return false;
            }
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            var text = property.GetString();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var parsedUnix))
            {
                try
                {
                    value = parsedUnix >= 100_000_000_000
                        ? DateTimeOffset.FromUnixTimeMilliseconds(checked((long)parsedUnix))
                        : DateTimeOffset.FromUnixTimeSeconds(checked((long)parsedUnix));
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
                {
                    return false;
                }
            }

            return DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value);
        }

        return false;
    }

    private static string? NormalizeRemotePath(string? value)
    {
        var path = value?.Trim().Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        while (path.Length > 1 && path.EndsWith('/'))
        {
            path = path[..^1];
        }

        return path;
    }
}
