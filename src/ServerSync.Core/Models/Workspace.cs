namespace ServerSync.Core.Models;

public sealed class SyncOptions
{
    /// <summary>三种工作模式。默认实时。</summary>
    public WorkMode WorkMode { get; set; } = WorkMode.Realtime;

    public ArchiveFormat FirstSyncFormat { get; set; } = ArchiveFormat.Auto;

    // ---- 删除保护 ----
    public bool UseTrash { get; set; } = true;

    public int TrashRetentionDays { get; set; } = 14;

    public int DeleteGuardThreshold { get; set; } = 20;

    public double DeleteGuardRatio { get; set; } = 0.10;

    /// <summary>变更量超此比例 → 疑似基线失效（目录被重建）。</summary>
    public double BaselineInvalidRatio { get; set; } = 0.80;

    // ---- 比对 ----
    public ChecksumPolicy Checksum { get; set; } = ChecksumPolicy.SizeAndTime;

    /// <summary>仅作用于跨端比较，绝不用于与基线比较。见规格 §5.4。</summary>
    public int ModifyWindowSeconds { get; set; } = 1;

    public bool FollowSymlinks { get; set; }

    // ---- 传输（实际传输由 Mutagen 负责；以下仅用于 DiffScanner 枚举与回滚执行）----
    public int ConnectionPoolSize { get; set; } = 4;

    /// <summary>实时模式的基线快照间隔（分钟）。</summary>
    public int ActivitySnapshotIntervalMinutes { get; set; } = 10;

    /// <summary>Mutagen 状态轮询间隔（秒）。</summary>
    public int PollIntervalSeconds { get; set; } = 2;
}

public sealed class CustomCommand
{
    public required string Name { get; init; }

    public required string RemoteCommand { get; init; }

    /// <summary>true=取输出展示，false=开终端交互。</summary>
    public bool Capture { get; init; } = true;

    public bool Enabled { get; set; } = true;
}

public sealed class Workspace
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Name { get; set; }

    /// <summary>ssh config 别名或 user@host。可从 ~/.ssh/config 导入。</summary>
    public required string SshHost { get; set; }

    public string? SshUser { get; set; }

    public int? SshPort { get; set; }

    public required string LocalPath { get; set; }

    public required string RemotePath { get; set; }

    public string ClaudeCommand { get; set; } = "claude";

    /// <summary>
    /// Claude 工作的子目录名（相对 <see cref="RemotePath"/>）。默认 "claude"，
    /// 完整工作目录 = <c>{RemotePath}/{ClaudeWorkingDir}</c>。原版默认 cd <RemotePath>，
    /// 这版默认 cd <RemotePath>/claude 作为项目级工作区（tmux new-session -A 用 -c 设初始工作目录）。
    /// </summary>
    public string ClaudeWorkingDir { get; set; } = "claude";

    /// <summary>远端 tmux 会话名，用于断线重连接回 Claude 会话。</summary>
    public string RemoteSessionId { get; set; } = string.Empty;

    /// <summary>本地 ttmux workspace 名，默认 serversync/&lt;Name&gt;。</summary>
    public string TtmuxWorkspace { get; set; } = string.Empty;

    public List<string> ExcludeRules { get; set; } = [.. DefaultExcludes];

    public List<string>? SensitivePatterns { get; set; }

    /// <summary>已放行的敏感文件。</summary>
    public List<string> SensitiveAllowlist { get; } = [];

    public SyncOptions Options { get; set; } = new();

    public List<CustomCommand> Commands { get; set; } = [];

    public string? PreSyncCommand { get; set; }

    public string? PostSyncCommand { get; set; }

    public string EffectiveTtmuxWorkspace =>
        string.IsNullOrWhiteSpace(TtmuxWorkspace) ? $"serversync/{Name}" : TtmuxWorkspace;

    public static readonly string[] DefaultExcludes =
    [
        "node_modules", "dist", "build", ".next", ".turbo", ".cache",
        ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache",
        ".git",
        "Thumbs.db", "desktop.ini", ".DS_Store", "*.pyc",
    ];

    /// <summary>与原版 .gitignore 中的敏感规则保持一致。</summary>
    public static readonly string[] DefaultSensitivePatterns =
    [
        ".env", ".env.*", "*.pem", "*.key", "id_rsa", "id_ed25519",
        "*.p12", "*.pfx", "credentials*",
    ];

    /// <summary>
    /// 硬编码排除，不可被用户配置删除。
    /// 这些目录位于同步根内部，若不排除会被双向同步导致无限膨胀。
    /// </summary>
    public static readonly string[] BuiltInExcludes =
    [
        ".serversync-trash",
        ".serversync-tmp-*",
        ".serversync-manifest.jsonl",
    ];
}

public sealed class AppConfig
{
    public Guid? CurrentWorkspaceId { get; set; }

    public List<Workspace> Workspaces { get; set; } = [];

    /// <summary>锁定的 Mutagen 版本，与实际不符则拒绝启动。见规格 §3.2。</summary>
    public string PinnedMutagenVersion { get; set; } = "0.18.1";

    public string? MutagenPath { get; set; }

    public string? TtmuxPath { get; set; }
}
