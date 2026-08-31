using System.Text.Json.Serialization;

namespace ServerSync.Core.Mutagen;

/// <summary>
/// 对应 mutagen pkg/api/models/synchronization.Session。
/// 字段依源码逐一核实（v0.18.1），勿凭猜修改。
///
/// ⚠ 解析陷阱一：Go 侧 Session 嵌入 *SessionState、Endpoint 嵌入 *EndpointState、
///   两者都嵌入 Configuration。嵌入指针非 nil 时，其字段会被【提升到父层级】，
///   在 JSON 中直接出现在父对象里，不是嵌套对象。因此本 DTO 是扁平结构。
///
/// ⚠ 解析陷阱二：大量字段带 omitempty，零值时【整个键不出现】。
///   例如无冲突时没有 "conflicts" 键（而非空数组），故全部用可空类型或默认值。
/// </summary>
public sealed class MutagenSession
{
    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public int Version { get; set; }

    /// <summary>RFC3339Nano 格式。</summary>
    [JsonPropertyName("creationTime")]
    public string CreationTime { get; set; } = string.Empty;

    [JsonPropertyName("creatingVersion")]
    public string CreatingVersion { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("labels")]
    public Dictionary<string, string>? Labels { get; set; }

    [JsonPropertyName("paused")]
    public bool Paused { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("alpha")]
    public MutagenEndpoint Alpha { get; set; } = new();

    [JsonPropertyName("beta")]
    public MutagenEndpoint Beta { get; set; } = new();

    // ---- 来自嵌入的 Configuration（实测确认会提升到 Session 层）----

    /// <summary>同步模式：two-way-safe / two-way-resolved / one-way-safe / one-way-replica。</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("ignore")]
    public MutagenIgnoreConfig? Ignore { get; set; }

    [JsonPropertyName("watch")]
    public MutagenWatchConfig? Watch { get; set; }

    // ---- 以下来自嵌入的 *SessionState，仅未暂停时存在 ----

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("successfulCycles")]
    public ulong SuccessfulCycles { get; set; }

    [JsonPropertyName("conflicts")]
    public List<MutagenConflict>? Conflicts { get; set; }

    [JsonPropertyName("excludedConflicts")]
    public ulong ExcludedConflicts { get; set; }

    // ---- 便利属性 ----

    /// <summary>会话是否处于 halt 状态（安全机制触发或连接错误）。</summary>
    [JsonIgnore]
    public bool IsHalted => !Paused && !string.IsNullOrEmpty(LastError);

    [JsonIgnore]
    public bool HasConflicts => Conflicts is { Count: > 0 } || ExcludedConflicts > 0;

    [JsonIgnore]
    public int ConflictCount => (Conflicts?.Count ?? 0) + (int)ExcludedConflicts;

    /// <summary>
    /// 实时同步会话是否已经稳定到可以复用其快照状态。
    ///
    /// 只有满足全部条件时，应用才可以跳过一次重复的 SSH 全量扫描：
    /// Mutagen 已完成至少一个周期、两端已连接且扫描完成、没有冲突/问题，
    /// 并且两端的文件统计一致。任何不确定状态都返回 false，由调用方执行完整扫描。
    /// </summary>
    [JsonIgnore]
    public bool CanReuseForReadOnlyScan =>
        !Paused &&
        Status == MutagenModes.Status.Watching &&
        !IsHalted &&
        SuccessfulCycles > 0 &&
        string.Equals(Mode, MutagenModes.TwoWaySafe, StringComparison.Ordinal) &&
        !HasConflicts &&
        Alpha.Connected && Alpha.Scanned &&
        Beta.Connected && Beta.Scanned &&
        !Alpha.HasProblems && !Beta.HasProblems &&
        Alpha.StagingProgress is null && Beta.StagingProgress is null &&
        Alpha.Files == Beta.Files &&
        Alpha.TotalFileSize == Beta.TotalFileSize;

    /// <summary>从 label 中取出 ServerSync 工作区 Id。</summary>
    public Guid? GetWorkspaceId()
    {
        if (Labels is null ||
            !Labels.TryGetValue(MutagenLabels.WorkspaceKey, out var raw))
        {
            return null;
        }

        return Guid.TryParse(raw, out var id) ? id : null;
    }
}

/// <summary>对应 models/synchronization.Endpoint（含提升的 EndpointState 字段）。</summary>
public sealed class MutagenEndpoint
{
    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = string.Empty;

    [JsonPropertyName("user")]
    public string? User { get; set; }

    [JsonPropertyName("host")]
    public string? Host { get; set; }

    [JsonPropertyName("port")]
    public int Port { get; set; }

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("connected")]
    public bool Connected { get; set; }

    // ---- 以下来自嵌入的 *EndpointState，仅 connected 时存在 ----

    [JsonPropertyName("scanned")]
    public bool Scanned { get; set; }

    [JsonPropertyName("directories")]
    public ulong Directories { get; set; }

    /// <summary>
    /// 最近一次快照中可同步文件条目数。
    /// DeleteGuard 直接用它检测"文件数骤降"，无需自己扫描算比例。
    /// 注意：它是上次扫描的计数，存在一个扫描周期的延迟。
    /// </summary>
    [JsonPropertyName("files")]
    public ulong Files { get; set; }

    [JsonPropertyName("symbolicLinks")]
    public ulong SymbolicLinks { get; set; }

    [JsonPropertyName("totalFileSize")]
    public ulong TotalFileSize { get; set; }

    [JsonPropertyName("scanProblems")]
    public List<MutagenProblem>? ScanProblems { get; set; }

    [JsonPropertyName("excludedScanProblems")]
    public ulong ExcludedScanProblems { get; set; }

    [JsonPropertyName("transitionProblems")]
    public List<MutagenProblem>? TransitionProblems { get; set; }

    [JsonPropertyName("excludedTransitionProblems")]
    public ulong ExcludedTransitionProblems { get; set; }

    [JsonPropertyName("stagingProgress")]
    public MutagenStagingProgress? StagingProgress { get; set; }

    [JsonIgnore]
    public bool HasProblems =>
        ScanProblems is { Count: > 0 } ||
        TransitionProblems is { Count: > 0 } ||
        ExcludedScanProblems > 0 ||
        ExcludedTransitionProblems > 0;
}

public sealed class MutagenProblem
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}

public sealed class MutagenConflict
{
    [JsonPropertyName("root")]
    public string? Root { get; set; }

    [JsonPropertyName("alphaChanges")]
    public List<MutagenChange>? AlphaChanges { get; set; }

    [JsonPropertyName("betaChanges")]
    public List<MutagenChange>? BetaChanges { get; set; }
}

public sealed class MutagenChange
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("old")]
    public MutagenFileEntry? Old { get; set; }

    [JsonPropertyName("new")]
    public MutagenFileEntry? New { get; set; }
}

public sealed class MutagenFileEntry
{
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("executable")]
    public bool Executable { get; set; }

    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("target")]
    public string? Target { get; set; }
}

/// <summary>rsync 暖存进度。仅在传输中存在。</summary>
public sealed class MutagenStagingProgress
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("receivedSize")]
    public ulong ReceivedSize { get; set; }

    [JsonPropertyName("expectedSize")]
    public ulong ExpectedSize { get; set; }

    [JsonPropertyName("receivedFiles")]
    public ulong ReceivedFiles { get; set; }

    [JsonPropertyName("expectedFiles")]
    public ulong ExpectedFiles { get; set; }

    [JsonPropertyName("totalReceivedSize")]
    public ulong TotalReceivedSize { get; set; }

    [JsonIgnore]
    public double Fraction => ExpectedFiles == 0
        ? 0
        : Math.Clamp((double)ReceivedFiles / ExpectedFiles, 0, 1);
}

public static class MutagenLabels
{
    public const string WorkspaceKey = "serversync-workspace";

    public static string Selector(Guid workspaceId) => $"{WorkspaceKey}={workspaceId}";

    public const string AnySelector = WorkspaceKey;
}

/// <summary>Configuration.ignore 的子结构。实测确认为 {"paths":[...]}。</summary>
public sealed class MutagenIgnoreConfig
{
    [JsonPropertyName("paths")]
    public List<string>? Paths { get; set; }
}

/// <summary>Configuration.watch 的子结构。实测确认为 {"mode":"portable"}。</summary>
public sealed class MutagenWatchConfig
{
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("pollingInterval")]
    public uint PollingInterval { get; set; }
}

/// <summary>Mutagen 同步模式与工作模式的映射。</summary>
public static class MutagenModes
{
    public const string TwoWaySafe = "two-way-safe";
    public const string TwoWayResolved = "two-way-resolved";
    public const string OneWaySafe = "one-way-safe";
    public const string OneWayReplica = "one-way-replica";

    public const string WatchPortable = "portable";
    public const string WatchForcePoll = "force-poll";
    public const string WatchNoWatch = "no-watch";

    /// <summary>
    /// 已实测确认的 status 取值（v0.18.1）。
    /// 注意：这是 JSON 中的枚举字符串，与人类可读输出（如 "Watching for changes"）不同。
    /// </summary>
    public static class Status
    {
        public const string Watching = "watching";
        public const string Transitioning = "transitioning";
        public const string Paused = "paused";
        public const string Connecting = "connecting-alpha";
        public const string ScanningAlpha = "scanning-alpha";
        public const string ScanningBeta = "scanning-beta";
        public const string Reconciling = "reconciling";
        public const string StagingAlpha = "staging-alpha";
        public const string StagingBeta = "staging-beta";
        public const string Saving = "saving";
    }
}
