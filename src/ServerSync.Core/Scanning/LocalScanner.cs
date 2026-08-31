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
///   3. EnumerateFiles 不返回空目录，必须单独枚举目录
/// </summary>
public sealed class LocalScanner
{
    public LocalScanResult Scan(
        string localRoot,
        IReadOnlyList<string>? excludeRules = null,
        bool longPathsEnabled = false,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(localRoot))
        {
            return new LocalScanResult([], RootExists: false, [], []);
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,      // 必须开：遇到无权限目录不抛异常
            // 只跳过 junction/symlink。刻意【不含 Hidden】——
            // 点开头的配置文件在 Windows 上常被标隐藏，业务上必须同步。
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchType = MatchType.Simple,
        };

        var rules = (excludeRules ?? [])
            .Concat(Workspace.BuiltInExcludes)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var skipped = new List<string>();
        var invalid = new List<(string Path, PathIssue Issue)>();

        // ---- 目录（含空目录，EnumerateFiles 拿不到）----
        foreach (var dir in SafeEnumerate(() =>
                     Directory.EnumerateDirectories(localRoot, "*", options)))
        {
            ct.ThrowIfCancellationRequested();

            var rel = TryRelative(localRoot, dir);
            if (rel is null || IsExcluded(rel, rules))
            {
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
                var info = new DirectoryInfo(dir);
                entries[rel] = new Entry(
                    Path: rel,
                    IsDir: true,
                    Size: 0,
                    MtimeMs: ToUnixMs(info.LastWriteTimeUtc),
                    UnixMode: TryGetUnixMode(dir),
                    IsSymlink: info.LinkTarget is not null,
                    LinkTarget: info.LinkTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(rel);
            }
        }

        // ---- 文件 ----
        foreach (var file in SafeEnumerate(() =>
                     Directory.EnumerateFiles(localRoot, "*", options)))
        {
            ct.ThrowIfCancellationRequested();

            var rel = TryRelative(localRoot, file);
            if (rel is null || IsExcluded(rel, rules))
            {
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
                var info = new FileInfo(file);
                entries[rel] = new Entry(
                    Path: rel,
                    IsDir: false,
                    Size: info.Length,
                    MtimeMs: ToUnixMs(info.LastWriteTimeUtc),
                    UnixMode: TryGetUnixMode(file),
                    IsSymlink: info.LinkTarget is not null,
                    LinkTarget: info.LinkTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件被占用或无权限 —— 记入清单，不中断整体
                skipped.Add(rel);
            }
        }

        return new LocalScanResult(entries, RootExists: true, skipped, invalid);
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
                continue;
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
