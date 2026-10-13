using ServerSync.Core.Models;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 两端同步后的最终复核结果。
/// 修改时间不属于一致性条件；它只在三方冲突裁决时用于选择源端。
/// </summary>
public sealed record EndpointAlignmentResult(
    IReadOnlyList<string> LocalOnly,
    IReadOnlyList<string> RemoteOnly,
    IReadOnlyList<string> TypeMismatches,
    IReadOnlyList<string> SizeMismatches,
    IReadOnlyList<string> ContentMismatches,
    IReadOnlyList<string> UnverifiedPaths)
{
    public bool IsAligned =>
        LocalOnly.Count == 0 &&
        RemoteOnly.Count == 0 &&
        TypeMismatches.Count == 0 &&
        SizeMismatches.Count == 0 &&
        ContentMismatches.Count == 0 &&
        UnverifiedPaths.Count == 0;

    public int DifferenceCount =>
        LocalOnly.Count +
        RemoteOnly.Count +
        TypeMismatches.Count +
        SizeMismatches.Count +
        ContentMismatches.Count +
        UnverifiedPaths.Count;

    /// <summary>生成适合状态栏和同步历史的短诊断，避免把数千路径全部塞进 UI。</summary>
    public string Describe(int maxPaths = 5)
    {
        if (IsAligned)
        {
            return "两端路径、类型、大小和内容均已对齐";
        }

        var parts = new List<string>();
        Add(parts, "仅本地", LocalOnly, maxPaths);
        Add(parts, "仅远端", RemoteOnly, maxPaths);
        Add(parts, "类型不一致", TypeMismatches, maxPaths);
        Add(parts, "大小不一致", SizeMismatches, maxPaths);
        Add(parts, "内容不一致", ContentMismatches, maxPaths);
        Add(parts, "未完成内容校验", UnverifiedPaths, maxPaths);

        return $"两端仍有 {DifferenceCount} 项未对齐：{string.Join("；", parts)}";
    }

    private static void Add(
        ICollection<string> parts,
        string label,
        IReadOnlyList<string> paths,
        int maxPaths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var shown = paths.Take(Math.Max(1, maxPaths));
        var suffix = paths.Count > maxPaths ? " 等" : string.Empty;
        parts.Add($"{label} {paths.Count}（{string.Join(", ", shown)}{suffix}）");
    }
}

/// <summary>
/// 比较两个已经扫描的同步端点。
/// 这里不比较 mtime：跨 Windows/Linux、首包解压和 Mutagen 落位都可能只改变时间，
/// 只要路径、类型以及内容一致，就应判定为已对齐；未启用内容校验时才使用大小作为
/// 内容身份的保守替代。文本行尾规范化后，内容相同但字节大小不同也属于已对齐。
/// </summary>
public static class EndpointAlignmentVerifier
{
    /// <summary>两端同时缺失也不等于传输成功，必须保留计划要求新增或修改的资产。</summary>
    public static void EnsureExpectedTransfersExist(IEnumerable<FileChange> changes,
        IReadOnlyDictionary<string, Entry> local, IReadOnlyDictionary<string, Entry> remote)
    {
        foreach (var change in changes.Where(c => !c.IsExcluded &&
                     c.Kind is ChangeKind.Add or ChangeKind.Modify))
        {
            if (!local.TryGetValue(change.Path, out var left) || left.IsDir != change.IsDir ||
                !remote.TryGetValue(change.Path, out var right) || right.IsDir != change.IsDir)
                throw new IOException($"同步未完成：预期保留的资产缺失或类型改变：{change.Path}；未写入共同基线");
        }
    }

    public static EndpointAlignmentResult Compare(
        IReadOnlyDictionary<string, Entry> local,
        IReadOnlyDictionary<string, Entry> remote,
        bool requireContentHash)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        var localOnly = new List<string>();
        var remoteOnly = new List<string>();
        var typeMismatches = new List<string>();
        var sizeMismatches = new List<string>();
        var contentMismatches = new List<string>();
        var unverified = new List<string>();

        var paths = new HashSet<string>(local.Keys, StringComparer.Ordinal);
        paths.UnionWith(remote.Keys);

        foreach (var path in paths.OrderBy(path => path, StringComparer.Ordinal))
        {
            var hasLocal = local.TryGetValue(path, out var left);
            var hasRemote = remote.TryGetValue(path, out var right);

            if (!hasRemote)
            {
                localOnly.Add(path);
                continue;
            }

            if (!hasLocal)
            {
                remoteOnly.Add(path);
                continue;
            }

            if (left!.IsDir != right!.IsDir ||
                left.IsSymlink != right.IsSymlink)
            {
                typeMismatches.Add(path);
                continue;
            }

            if (left.IsDir)
            {
                continue;
            }

            if (left.IsSymlink)
            {
                if (!string.Equals(left.LinkTarget, right.LinkTarget, StringComparison.Ordinal))
                {
                    contentMismatches.Add(path);
                }

                continue;
            }

            if (!requireContentHash)
            {
                if (left.Size != right.Size)
                {
                    sizeMismatches.Add(path);
                }

                continue;
            }

            if (left.Hash is null || right.Hash is null)
            {
                unverified.Add(path);
            }
            else if (!left.Hash.AsSpan().SequenceEqual(right.Hash))
            {
                contentMismatches.Add(path);
            }
        }

        return new EndpointAlignmentResult(
            localOnly,
            remoteOnly,
            typeMismatches,
            sizeMismatches,
            contentMismatches,
            unverified);
    }
}
