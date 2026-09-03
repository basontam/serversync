using System.Security.Cryptography;
using System.Text;

namespace ServerSync.Core.Models;

/// <summary>兼容早期配置格式的远端工作区路径迁移。</summary>
public static class WorkspacePathMigration
{
    public const string KnownManagedRoot = "/srv/example";

    private const string LegacyRoot = KnownManagedRoot;

    private const string DefaultClaudeFolder = "claude";

    private const string ManagedHost = "managed-example";

    private const string ManagedClaudeCommand = "claude-managed";

    /// <summary>将 SSH 主机名转换为稳定且安全的工作区目录名。</summary>
    internal static string SafeHostFolder(string raw)
    {
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray();

        var cleaned = string.Join('-', new string(chars)
            .Split('-', StringSplitOptions.RemoveEmptyEntries));

        return cleaned.Length == 0 ? "workspace" : cleaned;
    }

    /// <summary>判断 SSH 主机是否是需要特殊容器路径的 managed-example。</summary>
    public static bool IsManagedHost(string raw)
    {
        var host = raw.Trim();
        var at = host.LastIndexOf('@');
        if (at >= 0 && at < host.Length - 1)
        {
            host = host[(at + 1)..];
        }

        return string.Equals(host, ManagedHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 返回用于浏览的远端根目录。managed-example 的 Claude 容器路径是已知特殊配置，
    /// 其它主机必须使用 SSH 探测结果，不在这里猜测 Linux 目录。
    /// </summary>
    public static string DefaultRemoteRoot(string remoteRoot, string sshHost) =>
        IsManagedHost(sshHost) ? LegacyRoot : NormalizeRoot(remoteRoot);

    /// <summary>拼接 managed-example 预置使用的 Claude 远端目录。</summary>
    internal static string DefaultClaudePath(string remoteRoot) =>
        $"{remoteRoot.TrimEnd('/')}/{DefaultClaudeFolder}";

    /// <summary>返回工作区导入时使用的 Claude 入口；managed-example 必须使用受控容器快捷命令。</summary>
    internal static string DefaultClaudeCommand(string sshHost) =>
        IsManagedHost(sshHost) ? ManagedClaudeCommand : "claude";

    /// <summary>
    /// 生成未显式指定远端 tmux 会话名时使用的稳定名称。
    /// 同一台主机上的不同同步目录必须隔离，否则会把一个项目的 Claude 会话串到另一个项目。
    /// </summary>
    internal static string DefaultRemoteSessionId(string sshHost, string remotePath)
    {
        var normalizedPath = remotePath.Trim().Replace('\\', '/');
        while (normalizedPath.Length > 1 && normalizedPath.EndsWith('/'))
        {
            normalizedPath = normalizedPath[..^1];
        }

        if (normalizedPath.Length == 0)
        {
            normalizedPath = "/";
        }

        var leaf = normalizedPath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault() ?? "root";
        var hostPart = SafeHostFolder(sshHost);
        var pathPart = SafeHostFolder(leaf);
        var identity = Encoding.UTF8.GetBytes($"{sshHost.Trim()}\n{normalizedPath}");
        var suffix = Convert.ToHexString(SHA256.HashData(identity))[..10].ToLowerInvariant();

        return $"serversync-{hostPart}-{pathPart}-{suffix}";
    }

    /// <summary>判断是否是旧版本按主机生成的远端 tmux 会话名，而非用户自定义名称。</summary>
    public static bool IsLegacyRemoteSessionId(string? value, string sshHost)
    {
        var configured = value?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
        {
            return false;
        }

        var hostPart = SafeHostFolder(sshHost);
        return string.Equals(configured, hostPart, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(configured, $"crw-{hostPart}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 生成 SSH 主机导入时的默认远端路径。
    /// managed-example 使用已有的 Claude 根目录；其它主机只落到 workspace 根目录，
    /// 由用户通过远端目录选择功能决定具体项目目录。
    /// </summary>
    internal static string DefaultRemotePath(string remoteRoot, string sshHost) =>
        IsManagedHost(sshHost)
            ? DefaultClaudePath(LegacyRoot)
            : NormalizeRoot(remoteRoot);

    private static string NormalizeRoot(string path)
    {
        var normalized = path.TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    /// <summary>
    /// 清理早期默认路径：managed-example 保留 claude 子目录，其它主机回到 workspace 根目录。
    /// 只处理已知默认根下的生成路径，不改动用户自定义的其他远端路径。
    /// </summary>
    internal static bool Apply(AppConfig config)
    {
        var changed = false;
        var sharedClaudePath = DefaultClaudePath(LegacyRoot);

        foreach (var ws in config.Workspaces)
        {
            // 旧版本把 .git 作为默认排除项；现在 Git 历史和分支也必须双端可见。
            if (ws.ExcludeRules.RemoveAll(Workspace.IsGitMetadataRule) > 0)
            {
                changed = true;
            }

            var remote = ws.RemotePath.TrimEnd('/');
            var hostFolder = SafeHostFolder(ws.SshHost);
            var isManaged = IsManagedHost(ws.SshHost);
            var hostDefaultPath = $"{LegacyRoot}/{hostFolder}";
            var isMistakenHostPath =
                (string.Equals(remote, hostDefaultPath, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(
                     remote, $"{hostDefaultPath}/{DefaultClaudeFolder}",
                     StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(hostFolder, DefaultClaudeFolder, StringComparison.OrdinalIgnoreCase);
            var isSharedClaudePath = string.Equals(remote, sharedClaudePath, StringComparison.OrdinalIgnoreCase);
            var isLegacyRoot = string.Equals(remote, LegacyRoot, StringComparison.OrdinalIgnoreCase);
            var shouldNormalizeDefault =
                isMistakenHostPath || isSharedClaudePath || isLegacyRoot;

            if (isManaged &&
                (string.IsNullOrWhiteSpace(ws.ClaudeCommand) ||
                 string.Equals(ws.ClaudeCommand.Trim(), "claude", StringComparison.OrdinalIgnoreCase)))
            {
                ws.ClaudeCommand = ManagedClaudeCommand;
                changed = true;
            }

            // 旧版本按 SSH 主机生成远端 tmux 会话名；同一主机切换项目时会串到旧项目。
            if (IsLegacyRemoteSessionId(ws.RemoteSessionId, ws.SshHost))
            {
                ws.RemoteSessionId = string.Empty;
                changed = true;
            }

            if (shouldNormalizeDefault &&
                (string.IsNullOrWhiteSpace(ws.ClaudeWorkingDir) ||
                 string.Equals(ws.ClaudeWorkingDir, DefaultClaudeFolder, StringComparison.OrdinalIgnoreCase)))
            {
                var expected = isManaged ? sharedClaudePath : LegacyRoot;
                if (!string.Equals(ws.RemotePath.TrimEnd('/'), expected, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(ws.ClaudeWorkingDir))
                {
                    ws.RemotePath = expected;
                    ws.ClaudeWorkingDir = string.Empty;
                    changed = true;
                }
            }

            // 早期版本把 0（SizeAndTime）写入了所有工作区，导致仅 mtime
            // 不同的同内容文件被误判。没有独立的用户界面选项可保留这一旧
            // 行为，因此升级到默认的按需内容校验。
            if (ws.Options.Checksum == ChecksumPolicy.SizeAndTime)
            {
                ws.Options.Checksum = ChecksumPolicy.Checksum;
                changed = true;
            }
        }

        return changed;
    }
}
