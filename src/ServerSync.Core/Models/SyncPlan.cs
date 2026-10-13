namespace ServerSync.Core.Models;

/// <summary>文件系统条目。目录也要建模——空目录必须同步，见规格 §5.2。</summary>
public sealed record Entry(
    string Path,
    bool IsDir,
    long Size,
    long MtimeMs,
    int? UnixMode = null,
    bool IsSymlink = false,
    string? LinkTarget = null,
    byte[]? Hash = null);

public sealed record FileChange(
    ChangeKind Kind,
    ChangeFlow Flow,
    string Path,
    bool IsDir,
    long SourceBytes = 0,
    long TargetBytes = 0,
    DateTimeOffset? SourceMtime = null,
    DateTimeOffset? TargetMtime = null,
    bool IsSensitive = false,
    bool IsLocked = false,
    bool IsCaseConflict = false)
{
    /// <summary>用户在差异列表里临时勾掉。</summary>
    public bool IsExcluded { get; set; }

    /// <summary>
    /// 已确认传输方向，但引擎缺少共同基线或仍持有冲突。
    /// 执行前需要完整暂存源文件并原子替换目标，不能先删除目标再等待补回，
    /// 否则 Mutagen 仍可能把它判为冲突。
    /// </summary>
    public bool RequiresTargetReset { get; init; }

}

public sealed class ConflictItem
{
    public required string Path { get; init; }

    public required ConflictKind Kind { get; init; }

    public Entry? Local { get; init; }

    public Entry? Remote { get; init; }

    public ConflictResolution Resolution { get; set; } = ConflictResolution.Unresolved;
}

public sealed class SafetyReport
{
    public SafetyLevel Level { get; set; } = SafetyLevel.Ok;

    public int DeleteCount { get; set; }

    public double DeleteRatio { get; set; }

    /// <summary>变更量超阈值，疑似目录被重建、基线失效。</summary>
    public bool BaselineSuspect { get; set; }

    public List<string> SensitiveHits { get; } = [];

    public List<string> RootConfigDeletes { get; } = [];

    /// <summary>需用户手输的确认串（目标目录名）。</summary>
    public string? RequiredConfirmationToken { get; set; }
}

public sealed class SyncPlan
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public SyncRole Role { get; init; }

    public string WorkspaceName { get; init; } = string.Empty;

    public string LocalPath { get; init; } = string.Empty;

    public string RemotePath { get; init; } = string.Empty;

    public IReadOnlyList<FileChange> Changes { get; init; } = [];

    public IReadOnlyList<ConflictItem> Conflicts { get; init; } = [];

    public SafetyReport Safety { get; init; } = new();

    /// <summary>
    /// 只有明确选择“本地覆盖远端”或“远端覆盖本地”时才能执行；
    /// KeepBoth/Skip 当前没有安全、可验证的落地方式，不能伪装成已处理。
    /// </summary>
    public bool CanExecute =>
        Safety.Level != SafetyLevel.Blocked &&
        Conflicts.All(c => c.Resolution is
            ConflictResolution.KeepLocal or ConflictResolution.KeepRemote);

    public int AddCount => Changes.Count(c => c.Kind == ChangeKind.Add);

    public int ModifyCount => Changes.Count(c => c.Kind == ChangeKind.Modify);

    public int DeleteCount => Changes.Count(c => c.Kind == ChangeKind.Delete);

    public long TotalBytes => Changes.Sum(c => c.SourceBytes);
}
