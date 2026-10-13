using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Scanning;

/// <summary>
/// 把 Mutagen 会话中已经存在的真实冲突合并到应用的扫描计划。
///
/// DiffScanner 看到的是一次独立扫描和应用共同基线推导出的结果；实时会话
/// 还可能拥有一份更权威的冲突状态。如果两者不合并，应用会把同一个冲突
/// 显示成普通的“修改”，执行 flush 也不会改变 Mutagen 的冲突状态。
/// </summary>
public static class MutagenConflictProjector
{
    /// <summary>
    /// 执行前将已确认的修改方向交给引擎。首包只建立应用基线，新会话没有该基线；
    /// 扫描之后也可能才出现引擎冲突。这两种情况都必须先安全替换目标旧版本，
    /// 否则直接 create/flush 会把已确定方向的修改留成双方新增或修改冲突。
    /// </summary>
    public static IReadOnlyList<FileChange> PrepareForExecution(
        IEnumerable<FileChange> changes,
        IReadOnlyCollection<MutagenSession> sessions)
    {
        var roots = sessions.SelectMany(session => session.Conflicts ?? [])
            .Select(NormalizeRoot)
            .OfType<string>()
            .ToList();

        return changes.Select(change =>
            !change.IsExcluded && change.Kind == ChangeKind.Modify &&
            (sessions.Count == 0 || roots.Any(root => IsCovered(change.Path, root)))
                ? change with { RequiresTargetReset = true }
                : change).ToList();
    }

    public static SyncPlan MergeIntoPlan(
        SyncPlan plan,
        IEnumerable<MutagenConflict> mutagenConflicts,
        IReadOnlyDictionary<string, Entry> local,
        IReadOnlyDictionary<string, Entry> remote)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(mutagenConflicts);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);

        var candidates = mutagenConflicts
            .Select(conflict => (Conflict: conflict, Path: NormalizeRoot(conflict)))
            .Where(item => item.Path is not null)
            .GroupBy(item => item.Path!, StringComparer.Ordinal)
            .Select(group => (Conflict: group.First().Conflict, Path: group.Key))
            .OrderBy(item => item.Path.Length)
            .ThenBy(item => item.Path, StringComparer.Ordinal)
            .ToList();

        if (candidates.Count == 0)
        {
            return plan;
        }

        // 一个目录冲突可能同时包含多个子路径，只展示最上层冲突，避免重复裁决。
        var roots = new List<(MutagenConflict Conflict, string Path)>();
        foreach (var candidate in candidates)
        {
            if (!roots.Any(root => IsCovered(candidate.Path, root.Path)))
            {
                roots.Add(candidate);
            }
        }

        var existing = plan.Conflicts
            .ToDictionary(conflict => conflict.Path, StringComparer.Ordinal);
        var existingChanges = plan.Changes
            .Where(change => roots.Any(root => IsCovered(change.Path, root.Path)))
            .GroupBy(change => change.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var conflicts = plan.Conflicts
            .Where(conflict => !roots.Any(root => IsCovered(conflict.Path, root.Path)))
            .ToList();
        var changes = plan.Changes
            .Where(change => !roots.Any(root => IsCovered(change.Path, root.Path)))
            .ToList();

        foreach (var root in roots)
        {
            existing.TryGetValue(root.Path, out var oldConflict);
            var localEntry = ResolveEndpointEntry(
                root.Path, local, root.Conflict.AlphaChanges);
            var remoteEntry = ResolveEndpointEntry(
                root.Path, remote, root.Conflict.BetaChanges);

            if (TryBuildLatestWinnerChange(
                    root.Path,
                    existingChanges.GetValueOrDefault(root.Path),
                    localEntry,
                    remoteEntry,
                    out var latestChange))
            {
                changes.Add(latestChange);
                continue;
            }

            conflicts.Add(new ConflictItem
            {
                Path = root.Path,
                Kind = oldConflict?.Kind ?? DetermineKind(localEntry, remoteEntry),
                Local = localEntry ?? oldConflict?.Local,
                Remote = remoteEntry ?? oldConflict?.Remote,
                Resolution = oldConflict?.Resolution ?? ConflictResolution.Unresolved,
            });
        }

        return new SyncPlan
        {
            Id = plan.Id,
            CreatedAt = plan.CreatedAt,
            Role = plan.Role,
            WorkspaceName = plan.WorkspaceName,
            LocalPath = plan.LocalPath,
            RemotePath = plan.RemotePath,
            Changes = changes,
            Conflicts = conflicts,
            Safety = plan.Safety,
        };
    }

    private static string? NormalizeRoot(MutagenConflict conflict)
    {
        var raw = conflict.Root
            ?? conflict.AlphaChanges?.Select(change => change.Path)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path))
            ?? conflict.BetaChanges?.Select(change => change.Path)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var unified = raw.Trim().Replace('\\', '/');
        if (unified.StartsWith("/", StringComparison.Ordinal) ||
            unified.Split('/').Any(part => part is ".." or "."))
        {
            return null;
        }

        var normalized = WinPath.Normalize(unified);
        return normalized.Length == 0 ? null : normalized;
    }

    private static bool IsCovered(string path, string root) =>
        string.Equals(path, root, StringComparison.Ordinal) ||
        path.StartsWith(root + "/", StringComparison.Ordinal);

    private static Entry? ResolveEndpointEntry(
        string root,
        IReadOnlyDictionary<string, Entry> entries,
        IReadOnlyList<MutagenChange>? changes)
    {
        if (entries.TryGetValue(root, out var entry))
        {
            return entry;
        }

        if (changes is null)
        {
            return null;
        }

        var exact = changes.FirstOrDefault(change =>
            string.Equals(NormalizePath(change.Path), root, StringComparison.Ordinal));
        if (exact?.New is not null)
        {
            return FromMutagenEntry(root, exact.New);
        }

        // 根是目录时，Mutagen 可能只列出目录内的变更；用目录占位，
        // 这样“保留一端”仍然可以先移走另一端的整个冲突目录。
        if (changes.Any(change =>
                NormalizePath(change.Path) is { } path && IsCovered(path, root)))
        {
            return new Entry(root, IsDir: true, Size: 0, MtimeMs: 0);
        }

        return null;
    }

    private static Entry FromMutagenEntry(string path, MutagenFileEntry entry) =>
        new(
            Path: path,
            IsDir: IsDirectory(entry.Kind),
            Size: entry.Size > long.MaxValue ? long.MaxValue : (long)entry.Size,
            MtimeMs: 0,
            IsSymlink: IsSymlink(entry.Kind),
            LinkTarget: entry.Target);

    private static bool TryBuildLatestWinnerChange(
        string path,
        FileChange? existingChange,
        Entry? local,
        Entry? remote,
        out FileChange change)
    {
        change = default!;
        if (local is null || remote is null ||
            local.IsDir || remote.IsDir ||
            local.IsSymlink || remote.IsSymlink ||
            local.MtimeMs == remote.MtimeMs)
        {
            return false;
        }

        var keepLocal = local.MtimeMs > remote.MtimeMs;
        var source = keepLocal ? local : remote;
        var target = keepLocal ? remote : local;
        var flow = keepLocal
            ? ChangeFlow.LocalToRemote
            : ChangeFlow.RemoteToLocal;

        change = existingChange is null
            ? new FileChange(
                Kind: ChangeKind.Modify,
                Flow: flow,
                Path: path,
                IsDir: source.IsDir,
                SourceBytes: source.Size,
                TargetBytes: target.Size,
                SourceMtime: DateTimeOffset.FromUnixTimeMilliseconds(source.MtimeMs),
                TargetMtime: DateTimeOffset.FromUnixTimeMilliseconds(target.MtimeMs))
            {
                RequiresTargetReset = true,
            }
            : existingChange with
            {
                Kind = ChangeKind.Modify,
                Flow = flow,
                Path = path,
                IsDir = source.IsDir,
                SourceBytes = source.Size,
                TargetBytes = target.Size,
                SourceMtime = DateTimeOffset.FromUnixTimeMilliseconds(source.MtimeMs),
                TargetMtime = DateTimeOffset.FromUnixTimeMilliseconds(target.MtimeMs),
                RequiresTargetReset = true,
            };

        return true;
    }

    private static string? NormalizePath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : WinPath.Normalize(path.Trim());

    private static bool IsDirectory(string? kind) =>
        string.Equals(kind, "directory", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase);

    private static bool IsSymlink(string? kind) =>
        string.Equals(kind, "symbolic-link", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "symlink", StringComparison.OrdinalIgnoreCase);

    private static ConflictKind DetermineKind(Entry? local, Entry? remote) =>
        local is null || remote is null
            ? ConflictKind.DeletedVsModified
            : ConflictKind.BothModified;
}
