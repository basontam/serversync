namespace ServerSync.Core.Models;

public sealed class SyncOptions
{
    /// <summary>三种工作模式。默认实时。</summary>
    public WorkMode WorkMode { get; set; } = WorkMode.Realtime;

    public ArchiveFormat FirstSyncFormat { get; set; } = ArchiveFormat.Auto;

    /// <summary>下载完整后自动解压；关闭时 tar.gz 边下边解。</summary>
    public bool DownloadBeforeExtract { get; set; } = true;

    /// <summary>完整包可选 SCP；默认 SSH 直接写入文件，避免 SFTP 开销。</summary>
    public bool UseScpDownload { get; set; }

    // ---- 删除保护 ----
    public bool UseTrash { get; set; } = true;

    public int TrashRetentionDays { get; set; } = 14;

    public int DeleteGuardThreshold { get; set; } = 20;

    public double DeleteGuardRatio { get; set; } = 0.10;

    /// <summary>变更量超此比例 → 疑似基线失效（目录被重建）。</summary>
    public double BaselineInvalidRatio { get; set; } = 0.80;

    // ---- 比对 ----
    /// <summary>
    /// 默认使用按需内容校验：只有需要消除歧义的同路径文件才读取哈希。
    /// 这样不会把“跨端时间不同”误判为冲突，也不会每次重读整个工作区。
    /// </summary>
    public ChecksumPolicy Checksum { get; set; } = ChecksumPolicy.Checksum;

    /// <summary>仅作用于跨端比较，绝不用于与基线比较。</summary>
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

    /// <summary>
    /// SSH 登录用户的远端根目录，用于浏览子目录。
    /// 它与 RemotePath 分开保存：RemotePath 是实际同步目录，
    /// RemoteRootPath 是探测到的浏览根，避免选择子目录后丢失根目录。
    /// </summary>
    public string RemoteRootPath { get; set; } = string.Empty;

    public string ClaudeCommand { get; set; } = "claude";

    /// <summary>SSH 用户可读的远端 Claude 配置目录。设置后体检只检查此目录的 OAuth 缓存。</summary>
    public string? RemoteClaudeConfigDir { get; set; }

    /// <summary>Claude Code 对话会话 ID；为空时启动新会话。</summary>
    public string ClaudeSessionId { get; set; } = string.Empty;
    public bool SessionPathsPending { get; set; }

    // Called only by the confirmed picker. Keep the old pair intact until the new pair is saved.
    public void ConfirmClaudeBinding(string sessionId)
    {
        if (string.Equals(ClaudeSessionId, sessionId, StringComparison.OrdinalIgnoreCase)) { return; }
        RememberClaudeSessionPaths();
        if (RestoreClaudeSessionPaths(sessionId)) { SessionPathsPending = false; return; }
        ClaudeSessionId = sessionId;
        SessionPathsPending = true;
    }

    /// <summary>各会话已由用户确认的同步目录，不根据会话摘要或文件名猜测。</summary>
    public Dictionary<string, ClaudeSessionSyncPaths> ClaudeSessionPaths { get; set; } = [];

    public void RememberClaudeSessionPaths()
    {
        if (SessionPathsPending || string.IsNullOrWhiteSpace(ClaudeSessionId) || string.IsNullOrWhiteSpace(LocalPath) ||
            string.IsNullOrWhiteSpace(RemotePath)) { return; }
        ClaudeSessionPaths[ClaudeSessionId.Trim().ToLowerInvariant()] = new(
            SshHost, LocalPath, RemotePath, RemoteRootPath, RemoteSessionId, ClaudeWorkingDir);
    }

    public bool RestoreClaudeSessionPaths(string sessionId)
    {
        var id = sessionId.Trim();
        if (!ClaudeSessionPaths.TryGetValue(id.ToLowerInvariant(), out var paths) ||
            !string.Equals(paths.SshHost, SshHost, StringComparison.OrdinalIgnoreCase)) { return false; }
        ClaudeSessionId = id;
        LocalPath = paths.LocalPath;
        RemotePath = paths.RemotePath;
        RemoteRootPath = paths.RemoteRootPath;
        RemoteSessionId = paths.RemoteSessionId;
        ClaudeWorkingDir = paths.ClaudeWorkingDir;
        return true;
    }

    /// <summary>
    /// Claude 工作的可选子目录名（相对 <see cref="RemotePath"/>）。
    /// 留空时直接使用 RemotePath；RemotePath 本身就是同步根和 Claude 工作目录。
    /// 只有明确配置子目录时，才会使用 <c>{RemotePath}/{ClaudeWorkingDir}</c>。
    /// </summary>
    public string ClaudeWorkingDir { get; set; } = string.Empty;

    /// <summary>远端 tmux 会话名，用于断线重连接回 Claude 会话。</summary>
    public string RemoteSessionId { get; set; } = string.Empty;

    /// <summary>
    /// 实际使用的远端 tmux 会话名。留空或检测到旧版主机级默认值时，
    /// 按 SSH 主机和 Claude 工作目录生成，避免不同项目共用一个远端会话。
    /// </summary>
    public string EffectiveRemoteSessionId =>
        string.IsNullOrWhiteSpace(RemoteSessionId) ||
        WorkspacePathMigration.IsLegacyRemoteSessionId(RemoteSessionId, SshHost)
            ? WorkspacePathMigration.DefaultRemoteSessionId(SshHost, EffectiveClaudePath)
            : RemoteSessionId.Trim();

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

    /// <summary>Claude 实际运行目录；留空子目录时不改变 RemotePath。</summary>
    public string EffectiveClaudePath
    {
        get
        {
            var subdir = ClaudeWorkingDir?.Trim('/');
            return string.IsNullOrWhiteSpace(subdir)
                ? RemotePath
                : $"{RemotePath.TrimEnd('/')}/{subdir}";
        }
    }

    public static readonly string[] DefaultExcludes =
    [
        "node_modules", "dist", "build", ".next", ".turbo", ".cache",
        ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache",
        "Thumbs.db", "desktop.ini", ".DS_Store", "*.pyc",
    ];

    /// <summary>
    /// 构造实际传给扫描器、首包和 Mutagen 的排除规则。
    /// Git 元数据必须双端同步，即使旧配置仍保存了 .git，也不能重新排除它。
    /// </summary>
    public static List<string> BuildEffectiveExcludeRules(IEnumerable<string>? rules)
    {
        return (rules ?? [])
            .Concat(BuiltInExcludes)
            .Where(rule => !string.IsNullOrWhiteSpace(rule))
            .Where(rule => !IsGitMetadataRule(rule))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 普通工作树同步使用的排除规则。
    ///
    /// .git 不再作为普通文件逐个覆盖：提交对象、引用和分支由
    /// GitHistoryBridge 通过 Git 原生命令交接。这样既不会把 index、reflog
    /// 等易变文件当成冲突，也不会因为逐文件覆盖破坏另一端的历史。
    /// 首包打包仍使用 BuildEffectiveExcludeRules，以便把完整 Git 历史带到目标端。
    /// </summary>
    public static List<string> BuildWorktreeExcludeRules(IEnumerable<string>? rules) =>
        BuildEffectiveExcludeRules(rules)
            .Append(".git")
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>判断排除规则是否试图排除整个 .git 目录。</summary>
    public static bool IsGitMetadataRule(string? rule)
    {
        var normalized = rule?.Trim().TrimEnd('/', '\\');
        return string.Equals(normalized, ".git", StringComparison.OrdinalIgnoreCase);
    }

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

public sealed record ClaudeSessionSyncPaths(string SshHost, string LocalPath, string RemotePath,
    string RemoteRootPath, string RemoteSessionId, string ClaudeWorkingDir);

public sealed class AppConfig
{
    public Guid? CurrentWorkspaceId { get; set; }

    public List<Workspace> Workspaces { get; set; } = [];

    /// <summary>锁定的 Mutagen 版本，与实际不符则拒绝启动。</summary>
    public string PinnedMutagenVersion { get; set; } = "0.18.1";

    public string? MutagenPath { get; set; }

    public string? TtmuxPath { get; set; }
}
