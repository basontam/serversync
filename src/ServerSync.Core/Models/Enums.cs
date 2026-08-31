namespace ServerSync.Core.Models;

/// <summary>端点身份：固定不变。借鉴 Mutagen 的 alpha/beta 命名法，见规格 §2.1。</summary>
public enum Endpoint
{
    Local,
    Remote,
}

/// <summary>操作角色：每次操作决定。与端点身份分离。</summary>
public enum SyncRole
{
    Push,
    Pull,
    Merge,
}

/// <summary>单个文件的流向，由比对算法逐项决定。</summary>
public enum ChangeFlow
{
    None,
    LocalToRemote,
    RemoteToLocal,
}

/// <summary>三种工作模式，映射到 Mutagen 的 sync-mode + watch-mode 组合，见规格 §3.4。</summary>
public enum WorkMode
{
    /// <summary>two-way-safe + watch-mode=portable。默认。</summary>
    Realtime,

    /// <summary>two-way-safe + watch-mode=no-watch + flush。事前完整预览。</summary>
    Manual,

    /// <summary>one-way-replica + watch-mode=no-watch + flush。单向覆盖。</summary>
    Mirror,
}

public enum ChecksumPolicy
{
    SizeAndTime,
    Checksum,
    Always,
}

public enum ArchiveFormat
{
    Auto,
    TarGz,
    TarZst,
    Zip,
    SevenZip,
}

public enum ChangeKind
{
    Add,
    Modify,
    Delete,
    Attrib,
    Conflict,
    Skipped,
}

public enum ConflictKind
{
    BothModified,
    BothAdded,
    DeletedVsModified,
}

public enum ConflictResolution
{
    Unresolved,
    KeepLocal,
    KeepRemote,
    KeepBoth,
    Skip,
}

public enum SafetyLevel
{
    Ok,
    NeedsConfirmation,
    Blocked,
}

/// <summary>同步根的形态问题。借鉴 Mutagen 的两条约束，见规格 §2.6。</summary>
public enum RootIssue
{
    IsSymlink,
    SpansFilesystem,
    NotDirectory,
    NotAccessible,
}
