using ServerSync.Core.Models;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 决定哪些文件需要读取内容哈希。
///
/// 元数据扫描始终先行，只有同路径、同类型且可能存在歧义的文件才进入这里。
/// 大小不同的文本文件也必须进入哈希，以便识别 Windows CRLF 与 Linux LF
/// 造成的字节数差异；其余未变化文件继续复用缓存，避免每次重读整个工作区。
/// </summary>
public static class ContentHashCoordinator
{
    /// <summary>
    /// 返回需要在本地和远端做内容校验的相对路径。
    ///
    /// Checksum：
    /// - 没有基线时，校验两端同路径的普通文件（包括大小不同的文本文件）；
    /// - 有基线或端点指纹缓存时，只校验没有可复用内容身份的文件。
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

        foreach (var (path, localEntry) in local)
        {
            if (localEntry.IsDir || localEntry.IsSymlink ||
                !remote.TryGetValue(path, out var remoteEntry) ||
                remoteEntry.IsDir || remoteEntry.IsSymlink)
            {
                continue;
            }

            if (options.Checksum == ChecksumPolicy.Always ||
                !HasReusableHash(localEntry, baseline) ||
                !HasReusableHash(remoteEntry, baseline))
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
        => ReuseKnownHashes(baseline, entries);

    /// <summary>
    /// 从基线或某个端点的持久化指纹缓存复用内容哈希。
    /// 两者的命中规则相同，单独保留旧方法名兼容现有调用方。
    /// </summary>
    public static void ReuseKnownHashes(
        IReadOnlyDictionary<string, Entry> known,
        IDictionary<string, Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var (path, entry) in entries.ToList())
        {
            if (entry.IsDir || entry.IsSymlink || entry.Hash is not null ||
                !known.TryGetValue(path, out var knownEntry) ||
                knownEntry.Hash is null ||
                !SameMetadata(entry, knownEntry))
            {
                continue;
            }

            entries[path] = entry with { Hash = knownEntry.Hash };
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

    private static bool HasReusableHash(
        Entry entry,
        IReadOnlyDictionary<string, Entry> baseline)
    {
        return entry.Hash is not null ||
               baseline.TryGetValue(entry.Path, out var baseEntry) &&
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
