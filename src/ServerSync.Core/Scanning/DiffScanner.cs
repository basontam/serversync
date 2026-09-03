using ServerSync.Core.Models;
using ServerSync.Core.Platform;

namespace ServerSync.Core.Scanning;

/// <summary>存在性三元组，用于穷举比较。</summary>
internal enum Presence
{
    Absent,
    Present,
}

/// <summary>
/// 三方比较（基线 / 本地 / 远端）。
///
/// 用于手动与镜像模式的【事前预览】，以及实时模式基线快照的差异计算。
/// 普通新增/修改的传输由 Mutagen 负责；计划确认的删除项，以及按最新 mtime
/// 决定源端时需要移走的目标旧文件，由应用在刷新前先落实。
///
/// 实现要点（均为自审修订项）：
///   1. 参数名不能叫 base —— 那是 C# 关键字
///   2. 与基线比要【精确相等】，跨端比才用容差；混用会掩盖真实修改
///   3. 用存在性穷举 switch，避免 if...continue 依赖分支顺序的隐式保证
/// </summary>
public sealed class DiffScanner(SyncOptions? options = null)
{
    private readonly SyncOptions _options = options ?? new SyncOptions();

    /// <summary>空基线。首次比较（无基线快照）时传入。</summary>
    public static readonly IReadOnlyDictionary<string, Entry> NoBaseline =
        new Dictionary<string, Entry>(StringComparer.Ordinal);

    private long ModifyWindowMs => _options.ModifyWindowSeconds * 1000L;

    /// <summary>
    /// 合并模式：三方比较，产出变更与冲突。
    /// </summary>
    public SyncPlan PlanMerge(
        IReadOnlyDictionary<string, Entry> baseline,
        IReadOnlyDictionary<string, Entry> local,
        IReadOnlyDictionary<string, Entry> remote,
        string workspaceName = "",
        string localPath = "",
        string remotePath = "")
    {
        var changes = new List<FileChange>();
        var conflicts = new List<ConflictItem>();

        foreach (var path in AllPaths(baseline, local, remote))
        {
            baseline.TryGetValue(path, out var b);
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);

            var key = (P(b), P(l), P(r));

            switch (key)
            {
                // ---- 基线无记录：新增场景 ----
                case (Presence.Absent, Presence.Absent, Presence.Absent):
                    break;   // 理论不可达，防御性

                case (Presence.Absent, Presence.Present, Presence.Absent):
                    changes.Add(Make(ChangeKind.Add, ChangeFlow.LocalToRemote, l!, null));
                    break;

                case (Presence.Absent, Presence.Absent, Presence.Present):
                    changes.Add(Make(ChangeKind.Add, ChangeFlow.RemoteToLocal, r!, null));
                    break;

                case (Presence.Absent, Presence.Present, Presence.Present):
                    if (!EqualAcrossEnds(l!, r!))
                    {
                        conflicts.Add(new ConflictItem
                        {
                            Path = path,
                            Kind = ConflictKind.BothAdded,
                            Local = l,
                            Remote = r,
                        });
                    }

                    break;

                // ---- 基线有记录：删除场景 ----
                case (Presence.Present, Presence.Absent, Presence.Absent):
                    break;   // 两端都删，与基线一致，无需动作

                case (Presence.Present, Presence.Present, Presence.Absent):
                    if (EqualToBaseline(l!, b!))
                    {
                        // 远端删了、本地未动 → 本地也删
                        changes.Add(Make(ChangeKind.Delete, ChangeFlow.RemoteToLocal, l!, b));
                    }
                    else
                    {
                        conflicts.Add(new ConflictItem
                        {
                            Path = path,
                            Kind = ConflictKind.DeletedVsModified,
                            Local = l,
                            Remote = null,
                        });
                    }

                    break;

                case (Presence.Present, Presence.Absent, Presence.Present):
                    if (EqualToBaseline(r!, b!))
                    {
                        // 本地删了、远端未动 → 远端也删
                        changes.Add(Make(ChangeKind.Delete, ChangeFlow.LocalToRemote, r!, b));
                    }
                    else
                    {
                        conflicts.Add(new ConflictItem
                        {
                            Path = path,
                            Kind = ConflictKind.DeletedVsModified,
                            Local = null,
                            Remote = r,
                        });
                    }

                    break;

                // ---- 三方俱在：修改场景 ----
                case (Presence.Present, Presence.Present, Presence.Present):
                    ResolveModify(path, b!, l!, r!, changes, conflicts);
                    break;
            }
        }

        return new SyncPlan
        {
            Role = SyncRole.Merge,
            WorkspaceName = workspaceName,
            LocalPath = localPath,
            RemotePath = remotePath,
            Changes = changes,
            Conflicts = conflicts,
        };
    }

    /// <summary>
    /// 镜像模式：单向比较，目标端成为源端副本。不产生冲突。
    /// </summary>
    public SyncPlan PlanMirror(
        IReadOnlyDictionary<string, Entry> source,
        IReadOnlyDictionary<string, Entry> target,
        ChangeFlow flow,
        string workspaceName = "",
        string localPath = "",
        string remotePath = "")
    {
        var changes = new List<FileChange>();

        foreach (var (path, src) in source)
        {
            if (!target.TryGetValue(path, out var dst))
            {
                changes.Add(Make(ChangeKind.Add, flow, src, null));
            }
            else if (!EqualAcrossEnds(src, dst))
            {
                changes.Add(Make(ChangeKind.Modify, flow, src, dst));
            }
        }

        // 目标端多余文件需删除
        foreach (var (path, dst) in target)
        {
            if (!source.ContainsKey(path))
            {
                changes.Add(Make(ChangeKind.Delete, flow, dst, null));
            }
        }

        return new SyncPlan
        {
            Role = flow == ChangeFlow.LocalToRemote ? SyncRole.Push : SyncRole.Pull,
            WorkspaceName = workspaceName,
            LocalPath = localPath,
            RemotePath = remotePath,
            Changes = changes,
        };
    }

    private void ResolveModify(
        string path,
        Entry b,
        Entry l,
        Entry r,
        List<FileChange> changes,
        List<ConflictItem> conflicts)
    {
        // 先比较两端内容。同步/解压/跨文件系统传输可能只改变 mtime，
        // 不能因为其中一端看起来相对基线更新，就把相同内容再次列为差异。
        if (EqualAcrossEnds(l, r))
        {
            return;
        }

        var localChanged = !EqualToBaseline(l, b);
        var remoteChanged = !EqualToBaseline(r, b);

        switch (localChanged, remoteChanged)
        {
            case (false, false):
                return;   // 都没动

            case (true, false):
                changes.Add(Make(ChangeKind.Modify, ChangeFlow.LocalToRemote, l, r));
                return;

            case (false, true):
                changes.Add(Make(ChangeKind.Modify, ChangeFlow.RemoteToLocal, r, l));
                return;

            case (true, true):
                // 两端都相对共同基线发生变化时，最后修改时间较新的一端胜出。
                // Entry.MtimeMs 是文件系统的最后修改时间，不是创建时间；
                // 跨端无法稳定取得创建时间，因此不能把创建时间作为一致性依据。
                if (l.MtimeMs > r.MtimeMs)
                {
                    changes.Add(Make(
                        ChangeKind.Modify,
                        ChangeFlow.LocalToRemote,
                        l,
                        r,
                        requiresTargetReset: true));
                    return;
                }

                if (r.MtimeMs > l.MtimeMs)
                {
                    changes.Add(Make(
                        ChangeKind.Modify,
                        ChangeFlow.RemoteToLocal,
                        r,
                        l,
                        requiresTargetReset: true));
                    return;
                }

                conflicts.Add(new ConflictItem
                {
                    Path = path,
                    Kind = ConflictKind.BothModified,
                    Local = l,
                    Remote = r,
                });
                return;
        }
    }

    /// <summary>
    /// 与基线比：要求精确相等。
    /// 基线值来自我们自己上次同步时的读取，本应逐位一致；
    /// 引入容差会掩盖真实修改（例如格式化工具改了缩进但字节数不变，且在 1 秒内完成）。
    /// </summary>
    public bool EqualToBaseline(Entry current, Entry baseline)
    {
        if (current.IsDir != baseline.IsDir)
        {
            return false;
        }

        // 目录只比存在性，不比 size/mtime
        if (current.IsDir)
        {
            return true;
        }

        // 有双方哈希时，内容身份优先于文件系统时间。远端传输、解压或
        // 不同文件系统精度都可能改写 mtime；文本行尾转换也可能改变 Size，
        // 但不会改变规范化后的内容哈希。
        if (current.Hash is not null && baseline.Hash is not null)
        {
            return HashEqual(current.Hash, baseline.Hash);
        }

        if (current.Size != baseline.Size)
        {
            return false;
        }

        if (current.MtimeMs != baseline.MtimeMs)
        {
            return false;
        }

        if (_options.Checksum == ChecksumPolicy.Always)
        {
            // Always 模式没有拿到双方哈希时不能宣称内容相同。
            return false;
        }

        return true;
    }

    /// <summary>
    /// 跨端比：允许容差。
    /// NTFS 精度 100ns、ext4 1ns，SFTP 协议只保证秒级，跨 DST 边界还可能有偏差。
    /// </summary>
    public bool EqualAcrossEnds(Entry a, Entry b)
    {
        if (a.IsDir != b.IsDir)
        {
            return false;
        }

        if (a.IsDir)
        {
            return true;
        }

        // 只要一端已经提供哈希，就必须要求另一端也提供并比较；
        // 不能用“缺少哈希时直接当作相等”掩盖校验失败。
        if (a.Hash is not null || b.Hash is not null)
        {
            return a.Hash is not null &&
                   b.Hash is not null &&
                   HashEqual(a.Hash, b.Hash);
        }

        if (a.Size != b.Size)
        {
            return false;
        }

        if (Math.Abs(a.MtimeMs - b.MtimeMs) > ModifyWindowMs)
        {
            return false;
        }

        return _options.Checksum switch
        {
            ChecksumPolicy.SizeAndTime => true,
            ChecksumPolicy.Checksum => true,
            ChecksumPolicy.Always => false,
            _ => true,
        };
    }

    private static readonly string[] AlwaysHashPatterns =
    [
        "*.json", "*.yaml", "*.yml", "*.toml", "*.env", "*.env.*",
        "*.config", "*.lock", "*.ini", "*.properties",
    ];

    private const long AlwaysHashMaxBytes = 1L * 1024 * 1024;

    /// <summary>小体积关键文件强制走 hash：代价可忽略，收益明显。</summary>
    public static bool MustHash(Entry e)
    {
        if (e.IsDir || e.Size > AlwaysHashMaxBytes)
        {
            return false;
        }

        var name = e.Path.Contains('/', StringComparison.Ordinal)
            ? e.Path[(e.Path.LastIndexOf('/') + 1)..]
            : e.Path;

        return AlwaysHashPatterns.Any(p => Safety.DeleteGuard.MatchesGlob(p, name));
    }

    private static bool HashEqual(byte[]? x, byte[]? y)
    {
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        return x.AsSpan().SequenceEqual(y);
    }

    private static Presence P(Entry? e) => e is null ? Presence.Absent : Presence.Present;

    private static IEnumerable<string> AllPaths(
        IReadOnlyDictionary<string, Entry> a,
        IReadOnlyDictionary<string, Entry> b,
        IReadOnlyDictionary<string, Entry> c)
    {
        var set = new HashSet<string>(a.Keys, StringComparer.Ordinal);
        set.UnionWith(b.Keys);
        set.UnionWith(c.Keys);
        return set;
    }

    private static FileChange Make(
        ChangeKind kind,
        ChangeFlow flow,
        Entry source,
        Entry? target,
        bool requiresTargetReset = false) =>
        new(
            Kind: kind,
            Flow: flow,
            Path: source.Path,
            IsDir: source.IsDir,
            SourceBytes: source.Size,
            TargetBytes: target?.Size ?? 0,
            SourceMtime: DateTimeOffset.FromUnixTimeMilliseconds(source.MtimeMs),
            TargetMtime: target is null
                ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(target.MtimeMs))
        {
            RequiresTargetReset = requiresTargetReset,
        };
}

/// <summary>
/// 执行顺序编排。未定义顺序会必然出错。
/// </summary>
public static class ExecutionOrder
{
    /// <summary>
    /// 严格四阶段：
    ///   1. 创建目录（前序：父 → 子）
    ///   2. 传输文件（可并发）
    ///   3. 删除文件
    ///   4. 删除目录（后序：子 → 父）
    /// </summary>
    public static List<FileChange> Sort(IEnumerable<FileChange> changes)
    {
        var list = changes.Where(c => !c.IsExcluded).ToList();

        var dirCreates = list
            .Where(c => c.IsDir && c.Kind is ChangeKind.Add)
            .OrderBy(c => Depth(c.Path))                 // 前序
            .ThenBy(c => c.Path, StringComparer.Ordinal);

        var fileWrites = list
            .Where(c => !c.IsDir && c.Kind is ChangeKind.Add or ChangeKind.Modify or ChangeKind.Attrib)
            .OrderBy(c => c.Path, StringComparer.Ordinal);

        var fileDeletes = list
            .Where(c => !c.IsDir && c.Kind is ChangeKind.Delete)
            .OrderBy(c => c.Path, StringComparer.Ordinal);

        var dirDeletes = list
            .Where(c => c.IsDir && c.Kind is ChangeKind.Delete)
            .OrderByDescending(c => Depth(c.Path))       // 后序
            .ThenBy(c => c.Path, StringComparer.Ordinal);

        return [.. dirCreates, .. fileWrites, .. fileDeletes, .. dirDeletes];
    }

    private static int Depth(string path) => path.Count(ch => ch == '/');

    /// <summary>
    /// 检测文件↔目录类型互换。必须先删旧对象再建新对象，
    /// 否则 SFTP 会报 SSH_FX_FILE_ALREADY_EXISTS。
    /// </summary>
    public static List<string> FindTypeSwaps(
        IReadOnlyDictionary<string, Entry> source,
        IReadOnlyDictionary<string, Entry> target)
    {
        var swaps = new List<string>();

        foreach (var (path, src) in source)
        {
            if (target.TryGetValue(path, out var dst) && src.IsDir != dst.IsDir)
            {
                swaps.Add(path);
            }
        }

        return swaps;
    }

    /// <summary>
    /// 检测仅大小写不同的重命名。
    /// Windows 上 File.Move 同名不同大小写会失败，需经临时名两步移动。
    /// </summary>
    public static List<(string Source, string Target)> FindCaseOnlyRenames(
        IReadOnlyDictionary<string, Entry> source,
        IReadOnlyDictionary<string, Entry> target)
    {
        var result = new List<(string, string)>();

        var targetByLower = target.Keys
            .GroupBy(k => k.ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var path in source.Keys)
        {
            if (target.ContainsKey(path))
            {
                continue;   // 完全一致，非重命名
            }

            if (targetByLower.TryGetValue(path.ToLowerInvariant(), out var existing) &&
                !string.Equals(existing, path, StringComparison.Ordinal))
            {
                result.Add((existing, path));
            }
        }

        return result;
    }
}
