using System.Globalization;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 远端目录枚举。
///
/// 主路径用 `ssh + find -printf` —— **一次往返**拿到全部元数据（类型/大小/纳秒 mtime/
/// 权限位/软链目标/路径）。相比规格原先设想的「SFTP 递归列举 + 连接池」，
/// 万级文件从数千次往返降到 1 次，实测差异是数量级级别。
///
/// 回退路径：远端无 GNU find（BusyBox / macOS）时降级为 SFTP 递归。
/// </summary>
public sealed class RemoteScanner(ProcessRunner? runner = null)
{
    private readonly ProcessRunner _runner = runner ?? new ProcessRunner();

    /// <summary>字段分隔用 \t；路径放最后一列，避免路径含 \t 时错位。</summary>
    private const string PrintfFormat = @"%y\t%s\t%T@\t%m\t%l\t%p\n";

    public async Task<RemoteScanResult> ScanAsync(
        string sshHost,
        string remoteRoot,
        IReadOnlyList<string>? excludeRules = null,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var findCmd = BuildFindCommand(remoteRoot, excludeRules);

        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=30",
            sshHost,
            findCmd,
        };

        var r = await _runner.RunAsync(
            ssh, args, TimeSpan.FromMinutes(5), ct: ct).ConfigureAwait(false);

        // 目录不存在是正常情况（首包场景），返回空集而非报错
        if (!r.Success)
        {
            if (r.Combined.Contains("No such file", StringComparison.OrdinalIgnoreCase))
            {
                return new RemoteScanResult([], RootExists: false, UsedFallback: false);
            }

            // GNU find 缺失 → 需要回退
            if (r.Combined.Contains("-printf", StringComparison.Ordinal) ||
                r.Combined.Contains("unknown predicate", StringComparison.OrdinalIgnoreCase))
            {
                throw new RemoteScanUnsupportedException(
                    "远端 find 不支持 -printf（可能是 BusyBox 或 macOS），需改用 SFTP 回退路径。");
            }

            throw new ProcessException($"远端枚举失败：{r.Combined}", r);
        }

        var entries = ParseFindOutput(r.StdOut);
        return new RemoteScanResult(entries, RootExists: true, UsedFallback: false);
    }

    /// <summary>
    /// 构造远端命令。排除规则用 -prune 在远端就地过滤，避免传回无用数据。
    /// </summary>
    public static string BuildFindCommand(
        string remoteRoot,
        IReadOnlyList<string>? excludeRules)
    {
        var quotedRoot = ShellQuote(remoteRoot);
        var sb = new System.Text.StringBuilder();

        sb.Append("cd ").Append(quotedRoot).Append(" && find . -mindepth 1");

        // 内置排除必须始终生效
        var rules = (excludeRules ?? [])
            .Concat(Workspace.BuiltInExcludes)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (rules.Count > 0)
        {
            sb.Append(" \\( ");
            for (var i = 0; i < rules.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(" -o ");
                }

                // 目录名与通配都按 -name 匹配，命中即整枝剪掉
                sb.Append("-name ").Append(ShellQuote(rules[i]));
            }

            sb.Append(" \\) -prune -o ");
        }
        else
        {
            sb.Append(' ');
        }

        sb.Append("\\( -type f -o -type d -o -type l \\) -printf ")
          .Append(ShellQuote(PrintfFormat));

        return sb.ToString();
    }

    /// <summary>
    /// 解析 find -printf 输出。
    /// 每行：类型 \t 大小 \t mtime(秒.纳秒) \t 权限八进制 \t 软链目标 \t 路径
    /// </summary>
    public static Dictionary<string, Entry> ParseFindOutput(string stdout)
    {
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            // 只切前 5 个 \t，路径本身可能含 \t
            var parts = line.Split('\t', 6);
            if (parts.Length < 6)
            {
                continue;
            }

            var type = parts[0];
            var path = NormalizeFindPath(parts[5]);

            if (path.Length == 0)
            {
                continue;
            }

            var isDir = type == "d";
            var isLink = type == "l";

            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            var mtimeMs = ParseEpochToMs(parts[2]);

            int? mode = null;
            if (int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m))
            {
                // find %m 给的是八进制数字的十进制表示（如 664），转为实际权限位
                mode = Convert.ToInt32(m.ToString(CultureInfo.InvariantCulture), 8);
            }

            var linkTarget = isLink && parts[4].Length > 0 ? parts[4] : null;

            result[path] = new Entry(
                Path: path,
                IsDir: isDir,
                Size: isDir ? 0 : size,
                MtimeMs: mtimeMs,
                UnixMode: mode,
                IsSymlink: isLink,
                LinkTarget: linkTarget);
        }

        return result;
    }

    /// <summary>"1788182892.0164198700" → 毫秒。保留亚秒精度。</summary>
    public static long ParseEpochToMs(string epoch)
    {
        var dot = epoch.IndexOf('.', StringComparison.Ordinal);

        if (dot < 0)
        {
            return long.TryParse(epoch, out var whole) ? whole * 1000 : 0;
        }

        var secPart = epoch[..dot];
        var fracPart = epoch[(dot + 1)..];

        if (!long.TryParse(secPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sec))
        {
            return 0;
        }

        // 取前 3 位作为毫秒，不足补零
        var ms = 0L;
        for (var i = 0; i < 3; i++)
        {
            var digit = i < fracPart.Length && char.IsAsciiDigit(fracPart[i])
                ? fracPart[i] - '0'
                : 0;
            ms = (ms * 10) + digit;
        }

        return (sec * 1000) + ms;
    }

    /// <summary>find 输出的 "./a/b" → "a/b"，并做 NFC 归一化。</summary>
    private static string NormalizeFindPath(string raw)
    {
        var p = raw.Trim();
        if (p.StartsWith("./", StringComparison.Ordinal))
        {
            p = p[2..];
        }

        return WinPath.Normalize(p);
    }

    /// <summary>POSIX shell 单引号转义：' → '\''</summary>
    public static string ShellQuote(string value) =>
        "'" + value.Replace("'", @"'\''", StringComparison.Ordinal) + "'";

    /// <summary>探测远端能力，供首包与枚举路径决策。</summary>
    public async Task<RemoteCapabilities> ProbeAsync(
        string sshHost,
        string remoteRoot,
        string? sshPath = null,
        CancellationToken ct = default)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        // 一条命令拿齐：工具可用性 + 可用磁盘 + find 是否支持 -printf
        const string probe =
            "for c in tar gzip zstd zip 7z 7za tmux find; do " +
            "command -v \"$c\" >/dev/null 2>&1 && echo \"$c=1\" || echo \"$c=0\"; done; " +
            "find . -maxdepth 0 -printf '' >/dev/null 2>&1 && echo printf=1 || echo printf=0; " +
            "df -Pk . 2>/dev/null | awk 'NR==2{print \"freekb=\" $4}'";

        var args = new List<string>
        {
            "-o", "BatchMode=yes", "-o", "ConnectTimeout=10",
            sshHost,
            $"cd {ShellQuote(remoteRoot)} 2>/dev/null || cd ~; {probe}",
        };

        var r = await _runner.RunAsync(
            ssh, args, TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in r.StdOut.Split('\n'))
        {
            var t = line.Trim();
            var eq = t.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                map[t[..eq]] = t[(eq + 1)..];
            }
        }

        bool Has(string k) => map.TryGetValue(k, out var v) && v == "1";

        long freeKb = 0;
        if (map.TryGetValue("freekb", out var f))
        {
            long.TryParse(f, out freeKb);
        }

        return new RemoteCapabilities(
            HasTar: Has("tar"),
            HasGzip: Has("gzip"),
            HasZstd: Has("zstd"),
            HasZip: Has("zip"),
            HasSevenZip: Has("7z") || Has("7za"),
            HasTmux: Has("tmux"),
            SupportsFindPrintf: Has("printf"),
            FreeSpaceKb: freeKb);
    }
}

public sealed record RemoteScanResult(
    Dictionary<string, Entry> Entries,
    bool RootExists,
    bool UsedFallback)
{
    public int FileCount => Entries.Values.Count(e => !e.IsDir);

    public int DirCount => Entries.Values.Count(e => e.IsDir);

    public long TotalBytes => Entries.Values.Where(e => !e.IsDir).Sum(e => e.Size);

    /// <summary>目标端为空 —— 首包判定条件之一。</summary>
    public bool IsEmpty => Entries.Count == 0;
}

public sealed record RemoteCapabilities(
    bool HasTar,
    bool HasGzip,
    bool HasZstd,
    bool HasZip,
    bool HasSevenZip,
    bool HasTmux,
    bool SupportsFindPrintf,
    long FreeSpaceKb)
{
    /// <summary>
    /// 按可用性选首包格式。
    /// tar.gz 优先：两端工具链确定可用，且 mtime/权限/软链原生保真。
    /// </summary>
    public ArchiveFormat ChooseFormat(ArchiveFormat preferred)
    {
        if (preferred != ArchiveFormat.Auto && Supports(preferred))
        {
            return preferred;
        }

        if (HasTar && HasGzip)
        {
            return ArchiveFormat.TarGz;
        }

        if (HasSevenZip)
        {
            return ArchiveFormat.SevenZip;
        }

        if (HasZip)
        {
            return ArchiveFormat.Zip;
        }

        return ArchiveFormat.TarGz;   // 兜底，失败时由调用方报错
    }

    public bool Supports(ArchiveFormat f) => f switch
    {
        ArchiveFormat.TarGz => HasTar && HasGzip,
        ArchiveFormat.TarZst => HasTar && HasZstd,
        ArchiveFormat.Zip => HasZip || HasSevenZip,
        ArchiveFormat.SevenZip => HasSevenZip,
        ArchiveFormat.Auto => true,
        _ => false,
    };

    /// <summary>
    /// zip 路线需要远端额外一份磁盘（中央目录在尾部，无法流式）。
    /// 要求可用空间 > 预估包大小 × 1.2，预估用源大小的 40%（文本代码约 2.5:1）。
    /// </summary>
    public bool HasRoomForArchive(long sourceBytes)
    {
        var estimated = (long)(sourceBytes * 0.4 * 1.2);
        return FreeSpaceKb * 1024 > estimated;
    }
}

public sealed class RemoteScanUnsupportedException(string message) : Exception(message);
