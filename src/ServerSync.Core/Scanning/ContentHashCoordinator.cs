using ServerSync.Core.Models;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 决定哪些文件需要读取内容哈希。
///
/// 元数据扫描始终先行，只有同路径、同类型、同大小且可能存在歧义的文件
/// 才进入这里。这样可以消除“传输后 mtime 被改写”造成的假冲突，又不会把
/// 两端所有文件在每次操作中都重新读一遍。
/// </summary>
public static class ContentHashCoordinator
{
    /// <summary>
    /// 返回需要在本地和远端做内容校验的相对路径。
    ///
    /// Checksum：
    /// - 没有基线时，校验两端同路径同大小的文件；
    /// - 有基线时，只校验相对基线或跨端元数据发生变化的文件。
    /// Always：校验所有两端都存在且大小相同的文件。
    /// SizeAndTime：完全不读取内容。
    /// </summary>
    public static IReadOnlyList<string> SelectPaths(
        IReadOnlyDictionary<string, Entry> baseline,
        IReadOnlyDictionary<string, Entry> local,
        IReadOnlyDictionary<string, Entry> remote,
        SyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Checksum == ChecksumPolicy.SizeAndTime)
        {
            return [];
        }

        var result = new List<string>();
        var hasBaseline = baseline.Count > 0;

        foreach (var (path, localEntry) in local)
        {
            if (localEntry.IsDir || localEntry.IsSymlink ||
                !remote.TryGetValue(path, out var remoteEntry) ||
                remoteEntry.IsDir || remoteEntry.IsSymlink ||
                localEntry.Size != remoteEntry.Size)
            {
                continue;
            }

            if (options.Checksum == ChecksumPolicy.Always ||
                !hasBaseline ||
                !SameMetadata(localEntry, remoteEntry) ||
                !HasReusableBaselineHash(localEntry, baseline) ||
                !HasReusableBaselineHash(remoteEntry, baseline))
            {
                result.Add(path);
            }
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// 如果当前条目的元数据仍与基线一致且基线已有哈希，直接复用基线哈希，
    /// 避免为了判断“未变化”再次读取文件内容。
    /// </summary>
    public static void ReuseBaselineHashes(
        IReadOnlyDictionary<string, Entry> baseline,
        IDictionary<string, Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var (path, entry) in entries.ToList())
        {
            if (entry.IsDir || entry.IsSymlink ||
                !baseline.TryGetValue(path, out var baseEntry) ||
                baseEntry.Hash is null ||
                !SameMetadata(entry, baseEntry))
            {
                continue;
            }

            entries[path] = entry with { Hash = baseEntry.Hash };
        }
    }

    /// <summary>把读取到的哈希写回扫描条目。</summary>
    public static void ApplyHashes(
        IDictionary<string, Entry> entries,
        IReadOnlyDictionary<string, byte[]> hashes)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(hashes);

        foreach (var (path, hash) in hashes)
        {
            if (entries.TryGetValue(path, out var entry) &&
                !entry.IsDir && !entry.IsSymlink)
            {
                entries[path] = entry with { Hash = hash };
            }
        }
    }

    private static bool HasReusableBaselineHash(
        Entry entry,
        IReadOnlyDictionary<string, Entry> baseline)
    {
        return baseline.TryGetValue(entry.Path, out var baseEntry) &&
               baseEntry.Hash is not null &&
               SameMetadata(entry, baseEntry);
    }

    private static bool SameMetadata(Entry a, Entry b) =>
        a.IsDir == b.IsDir &&
        a.IsSymlink == b.IsSymlink &&
        a.Size == b.Size &&
        a.MtimeMs == b.MtimeMs;
}

/// <summary>一次本地或远端内容校验的结果。</summary>
public sealed record ContentHashResult(
    IReadOnlyDictionary<string, byte[]> Hashes,
    IReadOnlyList<string> FailedPaths)
{
    public int HashedCount => Hashes.Count;
}
