using ServerSync.Core.Models;
using ServerSync.Core.Platform;
using ServerSync.Core.Safety;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 本地目录枚举。
///
/// 三个必须注意的点（均为自审修订项）：
///   1. 类型是 `EnumerationOptions`，不是 AlphaFS 的 DirectoryEnumerationOptions
///   2. `AttributesToSkip` 默认值是 Hidden|System，必须显式覆盖 ——
///      否则 .env / .gitignore 在 Windows 上常被标记隐藏而被静默漏掉
///   3. 用 FileSystemEntries 单次遍历同时保留空目录，并可在排除目录处剪枝
/// </summary>
public sealed class LocalScanner
{
    public LocalScanResult Scan(
        string localRoot,
        IReadOnlyList<string>? excludeRules = null,
        bool longPathsEnabled = false,
        CancellationToken ct = default,
        Action<ScanProgress>? progress = null,
        bool includeGitMetadata = true)
    {
        if (!Directory.Exists(localRoot))
        {
            return new LocalScanResult([], RootExists: false, [], []);
        }

        var options = new EnumerationOptions
        {
            // 下面由 pending 栈控制逐层遍历；这里必须关闭递归，
            // 否则每处理一个子目录都会再次枚举它的整棵子树。
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,      // 必须开：遇到无权限目录不抛异常
            // 只跳过 junction/symlink。刻意【不含 Hidden】——
            // 点开头的配置文件在 Windows 上常被标隐藏，业务上必须同步。
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchType = MatchType.Simple,
        };

        // 首包需要枚举 .git 以校验完整历史；普通差异扫描则由
        // GitHistoryBridge 处理 Git，避免把 index/reflog 当作普通文件。
        var rules = includeGitMetadata
            ? Workspace.BuildEffectiveExcludeRules(excludeRules)
            : Workspace.BuildWorktreeExcludeRules(excludeRules);

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var skipped = new List<string>();
        var invalid = new List<(string Path, PathIssue Issue)>();

        // 单次遍历同时拿目录和文件，并在发现排除目录时直接剪枝。
        // 原实现分别递归 EnumerateDirectories/EnumerateFiles，导致大型
        // node_modules 等排除目录被完整走两遍，这是扫描慢的主要来源。
        var pending = new Stack<string>();
        pending.Push(localRoot);
        var scanned = 0;
        var lastReported = 0;

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var currentDirectory = pending.Pop();

            foreach (var path in SafeEnumerate(() =>
                         Directory.EnumerateFileSystemEntries(currentDirectory, "*", options)))
            {
                ct.ThrowIfCancellationRequested();

                var rel = TryRelative(localRoot, path);
                if (rel is null || IsExcluded(rel, rules))
                {
                    // 目录排除也在这里剪枝：不把它加入 pending，避免继续扫描整棵子树。
                    continue;
                }

                var issue = WinPath.Validate(rel, localRoot, longPathsEnabled);
                if (issue is not null)
                {
                    invalid.Add((rel, issue.Value));
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // 与 EnumerationOptions 保持一致：不跟随 junction/symlink。
                        continue;
                    }

                    var isDir = (attributes & FileAttributes.Directory) != 0;
                    FileSystemInfo info = isDir
                        ? new DirectoryInfo(path)
                        : new FileInfo(path);

                    entries[rel] = new Entry(
                        Path: rel,
                        IsDir: isDir,
                        Size: isDir ? 0 : ((FileInfo)info).Length,
                        MtimeMs: ToUnixMs(info.LastWriteTimeUtc),
                        UnixMode: TryGetUnixMode(path),
                        IsSymlink: info.LinkTarget is not null,
                        LinkTarget: info.LinkTarget);

                    scanned++;
                    if (progress is not null &&
                        (scanned == 1 || scanned % 100 == 0))
                    {
                        progress(new ScanProgress(scanned));
                        lastReported = scanned;
                    }

                    if (isDir)
                    {
                        pending.Push(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 文件被占用或无权限 —— 记入清单，不中断整体
                    skipped.Add(rel);
                }
            }
        }

        if (progress is not null && lastReported != scanned)
        {
            progress(new ScanProgress(scanned));
        }

        return new LocalScanResult(entries, RootExists: true, skipped, invalid);
    }

    /// <summary>
    /// 对指定的本地文件顺序读取 SHA-256。
    /// 调用方先用元数据筛选路径，因此这里不会无条件重读整个工作区；
    /// 顺序读取和单线程执行也能避免在同步目录位于机械盘时制造额外压力。
    /// </summary>
    public static ContentHashResult HashEntries(
        string localRoot,
        IReadOnlyDictionary<string, Entry> entries,
        IEnumerable<string> paths,
        CancellationToken ct = default,
        Action<ScanProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(paths);

        var hashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var failed = new List<string>();
        var count = 0;

        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();

            if (!entries.TryGetValue(path, out var entry) ||
                entry.IsDir || entry.IsSymlink)
            {
                continue;
            }

            try
            {
                var fullPath = WinPath.ToLocal(localRoot, path);
                using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 1024 * 1024,
                    options: FileOptions.SequentialScan);

                hashes[path] = ContentHasher.Compute(stream, path);
                count++;
                if (progress is not null && (count == 1 || count % 100 == 0))
                {
                    progress(new ScanProgress(count));
                }
            }
            catch (Exception ex) when (
                ex is FileNotFoundException or DirectoryNotFoundException or
                IOException or UnauthorizedAccessException)
            {
                // 文件可能在元数据扫描后被移动或删除；交给后续差异计算重新判断。
                failed.Add(path);
            }
        }

        if (progress is not null && count > 0 && count % 100 != 0)
        {
            progress(new ScanProgress(count));
        }

        return new ContentHashResult(hashes, failed);
    }

    /// <summary>
    /// 检测同一目录下仅大小写不同的同名条目。
    /// 本地 NTFS 大小写不敏感、远端 Linux 敏感 → 会导致反复同步。
    /// </summary>
    public static List<string> FindCaseConflicts(IReadOnlyDictionary<string, Entry> entries)
    {
        var groups = entries.Keys
            .GroupBy(k => k.ToLowerInvariant(), StringComparer.Ordinal)
            .Where(g => g.Count() > 1);

        return groups.SelectMany(g => g).OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    /// <summary>检测文件是否被占用（用于同步前预检）。</summary>
    public static bool IsLocked(string fullPath)
    {
        try
        {
            using var fs = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            // 必须排在 IOException 之前 —— 它是 IOException 的子类
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsExcluded(string relativePath, IReadOnlyList<string> rules)
    {
        if (rules.Count == 0)
        {
            return false;
        }

        // 规则可匹配任一路径段（目录名）或文件名
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var rule in rules)
        {
            foreach (var seg in segments)
            {
                if (DeleteGuard.MatchesGlob(rule, seg))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? TryRelative(string root, string fullPath)
    {
        try
        {
            return WinPath.ToRelative(root, fullPath);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 包装枚举：IgnoreInaccessible 覆盖不到的极端情况（如枚举中途目录被删）
    /// 仍可能抛异常，此处兜底为空序列。
    /// </summary>
    private static IEnumerable<string> SafeEnumerate(Func<IEnumerable<string>> factory)
    {
        IEnumerator<string> it;
        try
        {
            it = factory().GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        while (true)
        {
            string current;
            try
            {
                if (!it.MoveNext())
                {
                    break;
                }

                current = it.Current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 枚举器在权限变化或目录被删除时可能在 MoveNext 抛异常。
                // 继续调用同一个枚举器会形成无休止的紧循环，必须结束当前目录。
                break;
            }

            yield return current;
        }

        it.Dispose();
    }

    private static long ToUnixMs(DateTime utc) =>
        new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static int? TryGetUnixMode(string path)
    {
        // Windows 上 UnixFileMode 无实际意义，返回 null 避免污染比较
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return (int)File.GetUnixFileMode(path);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>目录扫描的轻量进度，不携带文件内容。</summary>
public sealed record ScanProgress(int EntryCount);

public sealed record LocalScanResult(
    Dictionary<string, Entry> Entries,
    bool RootExists,
    IReadOnlyList<string> Skipped,
    IReadOnlyList<(string Path, PathIssue Issue)> Invalid)
{
    public int FileCount => Entries.Values.Count(e => !e.IsDir);

    public int DirCount => Entries.Values.Count(e => e.IsDir);

    public long TotalBytes => Entries.Values.Where(e => !e.IsDir).Sum(e => e.Size);

    public bool IsEmpty => Entries.Count == 0;

    public bool HasProblems => Skipped.Count > 0 || Invalid.Count > 0;
}
