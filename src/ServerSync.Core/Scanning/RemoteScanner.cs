using System.Globalization;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 远端目录枚举。
///
/// 主路径用 `ssh + find -printf` —— **一次往返**拿到全部元数据（类型/大小/纳秒 mtime/
/// 权限位/软链目标/路径）。相比 SFTP 递归列举，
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
        CancellationToken ct = default,
        Action<ScanProgress>? progress = null,
        bool includeGitMetadata = true)
    {
        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var findCmd = BuildFindCommand(remoteRoot, excludeRules, includeGitMetadata);

        var args = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=30",
            sshHost,
            findCmd,
        };

        var streamedEntries = 0;
        var r = await _runner.RunAsync(
            ssh,
            args,
            TimeSpan.FromMinutes(5),
            onOutputLine: line =>
            {
                if (!LooksLikeFindRecord(line))
                {
                    return;
                }

                var count = Interlocked.Increment(ref streamedEntries);
                if (progress is not null &&
                    (count == 1 || count % 100 == 0))
                {
                    progress(new ScanProgress(count));
                }
            },
            ct: ct).ConfigureAwait(false);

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
        if (progress is not null && streamedEntries != entries.Count)
        {
            progress(new ScanProgress(entries.Count));
        }

        return new RemoteScanResult(entries, RootExists: true, UsedFallback: false);
    }

    /// <summary>
    /// 顺序读取指定远端文件的 SHA-256。
    ///
    /// 只有差异计算选出的候选路径才会调用此方法；路径按长度分批，
    /// 每批只建立一个 SSH 连接，避免对容器发起逐文件连接或并发哈希。
    /// </summary>
    public async Task<ContentHashResult> HashAsync(
        string sshHost,
        string remoteRoot,
        IEnumerable<string> paths,
        string? sshPath = null,
        CancellationToken ct = default,
        Action<ScanProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var requested = paths
            .Distinct(StringComparer.Ordinal)
            .Select(ValidateRelativePath)
            .ToList();
        var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        if (requested.Count == 0)
        {
            return new ContentHashResult(hashes, []);
        }

        var ssh = sshPath ?? ToolLocator.FindSsh()
            ?? throw new InvalidOperationException("未找到 ssh.exe");

        var hashed = 0;
        foreach (var batch in SplitHashBatches(requested))
        {
            ct.ThrowIfCancellationRequested();

            var args = new List<string>
            {
                "-o", "BatchMode=yes",
                "-o", "ConnectTimeout=10",
                "-o", "ServerAliveInterval=30",
                sshHost,
                BuildHashCommand(remoteRoot, batch),
            };

            var result = await _runner.RunAsync(
                ssh,
                args,
                TimeSpan.FromMinutes(5),
                ct: ct).ConfigureAwait(false);

            var parsedHashes = ParseHashOutput(result.StdOut);
            foreach (var (path, hash) in parsedHashes)
            {
                hashes[path] = hash;
                hashed++;
                if (progress is not null && (hashed == 1 || hashed % 100 == 0))
                {
                    progress(new ScanProgress(hashed));
                }
            }

            // 文件可能在 find 与哈希之间被删除，此时 sha256sum 会返回非零，
            // 但已有的哈希仍然有效；只有完全没有结果时才把它视为环境错误。
            if (!result.Success &&
                !result.StdErr.Contains("No such file", StringComparison.OrdinalIgnoreCase) &&
                !result.StdErr.Contains("cannot open", StringComparison.OrdinalIgnoreCase) &&
                !result.StdErr.Contains("failed to open", StringComparison.OrdinalIgnoreCase) &&
                parsedHashes.Count == 0)
            {
                throw new ProcessException($"远端内容校验失败：{result.Combined}", result);
            }
        }

        if (progress is not null && hashed > 0 && hashed % 100 != 0)
        {
            progress(new ScanProgress(hashed));
        }

        var failed = requested
            .Where(path => !hashes.ContainsKey(path))
            .ToList();
        return new ContentHashResult(hashes, failed);
    }

    /// <summary>构造远端哈希命令，兼容 GNU/Linux 的 sha256sum 与 macOS 的 shasum。</summary>
    public static string BuildHashCommand(
        string remoteRoot,
        IEnumerable<string> relativePaths)
    {
        var paths = relativePaths
            .Select(ValidateRelativePath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths.Count == 0)
        {
            throw new ArgumentException("内容校验路径不能为空", nameof(relativePaths));
        }

        var rawPaths = paths
            .Where(path => !ContentHasher.ShouldNormalizeLineEndings(path))
            .ToList();
        var textPaths = paths
            .Where(ContentHasher.ShouldNormalizeLineEndings)
            .ToList();
        var root = ShellQuote(remoteRoot);
        var command = new System.Text.StringBuilder($"cd {root} && ");

        // 文件哈希直接走 sha256sum/shasum；文本哈希先移除每行末尾的 CR。
        // 两种路径共用同一次 SSH 连接，避免为行尾兼容增加往返次数。
        command.Append("if command -v sha256sum >/dev/null 2>&1; then ");
        command.Append("hash_files() { sha256sum -b -- \"$@\"; }; ");
        command.Append("hash_stdin() { sha256sum -b; }; ");
        command.Append("elif command -v shasum >/dev/null 2>&1; then ");
        command.Append("hash_files() { shasum -a 256 -- \"$@\"; }; ");
        command.Append("hash_stdin() { shasum -a 256; }; ");
        command.Append("else echo 'ServerSync: no SHA-256 utility found' >&2; exit 127; fi; ");
        command.Append("status=0; ");

        if (rawPaths.Count > 0)
        {
            command.Append("if ! hash_files ")
                .Append(string.Join(' ', rawPaths.Select(ShellQuote)))
                .Append("; then status=1; fi; ");
        }

        if (textPaths.Count > 0)
        {
            command.Append("for p in ")
                .Append(string.Join(' ', textPaths.Select(ShellQuote)))
                .Append("; do ")
                .Append("if [ ! -r \"./$p\" ]; then ")
                .Append("printf 'ServerSync: No such file: %s\\n' \"$p\" >&2; ")
                .Append("status=1; continue; fi; ")
                .Append("digest=$(sed -e 's/\\r$//' \"./$p\" | hash_stdin); ")
                .Append("digest=${digest%% *}; ")
                .Append("if [ -z \"$digest\" ]; then ")
                .Append("printf 'ServerSync: failed to open: %s\\n' \"$p\" >&2; ")
                .Append("status=1; continue; fi; ")
                .Append("printf '%s  %s\\n' \"$digest\" \"$p\"; ")
                .Append("done;");
        }

        command.Append("exit \"$status\";");
        return command.ToString();
    }

    /// <summary>解析 sha256sum/shasum 的“哈希 + 路径”输出。</summary>
    public static Dictionary<string, byte[]> ParseHashOutput(string stdout)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 66 || !IsHexDigest(line.AsSpan(0, 64)))
            {
                continue;
            }

            var pathStart = 64;
            while (pathStart < line.Length && line[pathStart] == ' ')
            {
                pathStart++;
            }

            if (pathStart < line.Length && line[pathStart] == '*')
            {
                pathStart++;
            }

            if (pathStart >= line.Length)
            {
                continue;
            }

            var path = WinPath.Normalize(line[pathStart..]);
            if (path.Length == 0)
            {
                continue;
            }

            try
            {
                result[path] = Convert.FromHexString(line[..64]);
            }
            catch (FormatException)
            {
                // IsHexDigest 已经过滤，这里只防止异常格式的单行中断整批解析。
            }
        }

        return result;
    }

    private static bool IsHexDigest(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<IReadOnlyList<string>> SplitHashBatches(
        IReadOnlyList<string> paths)
    {
        // Windows CreateProcess 的命令行上限约为 32K；ssh 的远端命令还会
        // 经过 ArgumentList 转换和引号转义，因此不能把批次做到 64K。
        // 16K 为远端路径、中文文件名和转义预留足够余量，避免启动阶段报
        // “文件名或扩展名太长”。批次仍按顺序执行，不会增加远端并发压力。
        const int maxCommandLength = 16 * 1024;
        var batch = new List<string>();
        var length = 0;

        foreach (var path in paths)
        {
            var additional = path.Length + 4;
            if (batch.Count > 0 && length + additional > maxCommandLength)
            {
                yield return batch;
                batch = [];
                length = 0;
            }

            batch.Add(path);
            length += additional;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    private static string ValidateRelativePath(string path)
    {
        var rawPath = path.Replace('\\', '/');
        var rawParts = rawPath.Split('/', StringSplitOptions.None);
        if (string.IsNullOrWhiteSpace(path) ||
            rawPath.StartsWith("/", StringComparison.Ordinal) ||
            rawParts.Any(part => part.Length == 0 || part is "." or ".."))
        {
            throw new ArgumentException($"远端内容校验路径不是有效的相对路径：{path}", nameof(path));
        }

        var normalized = WinPath.Normalize(rawPath);
        if (normalized.Length == 0)
        {
            throw new ArgumentException($"远端内容校验路径不是有效的相对路径：{path}", nameof(path));
        }

        return normalized;
    }

    private static bool LooksLikeFindRecord(string line) =>
        line.Length > 1 && line[1] == '\t' &&
        line[0] is 'f' or 'd' or 'l';

    /// <summary>
    /// 构造远端命令。排除规则用 -prune 在远端就地过滤，避免传回无用数据。
    /// </summary>
    public static string BuildFindCommand(
        string remoteRoot,
        IReadOnlyList<string>? excludeRules,
        bool includeGitMetadata = true)
    {
        var quotedRoot = ShellQuote(remoteRoot);
        var sb = new System.Text.StringBuilder();

        // 不跨越工作区内部的挂载点，避免把容器挂载的巨大目录误当作项目内容递归扫描。
        sb.Append("cd ").Append(quotedRoot).Append(" && find . -xdev -mindepth 1");

        // 内置排除必须始终生效
        // 首包清单需要包含完整 .git；普通差异清单将 Git 交给
        // GitHistoryBridge，避免扫描 .git 内的大量易变元数据。
        var rules = includeGitMetadata
            ? Workspace.BuildEffectiveExcludeRules(excludeRules)
            : Workspace.BuildWorktreeExcludeRules(excludeRules);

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

    internal static string RemotePathExpression(string path)
    {
        var trimmed = path.Trim();
        if (trimmed == "~") { return "\"$HOME\""; }
        return trimmed.StartsWith("~/", StringComparison.Ordinal)
            ? "\"$HOME/\"" + ShellQuote(trimmed[2..])
            : ShellQuote(trimmed);
    }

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
