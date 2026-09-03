using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerSync.Core.Models;

namespace ServerSync.Core.Services;

/// <summary>
/// 配置持久化。%APPDATA%\ServerSync\config.json
///
/// 写入采用「临时文件 → 备份现有 → 替换」三步，保证：
///   1. 进程崩在写一半时，原配置仍完好
///   2. 配置损坏可从 .bak 回滚
/// 原版 macOS 只用 .atomic 写，没有备份回滚。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _lock = new();

    public ConfigStore(string? configPath = null)
    {
        ConfigPath = configPath ?? DefaultPath;
        BackupPath = ConfigPath + ".bak";
    }

    public string ConfigPath { get; }

    public string BackupPath { get; }

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ServerSync",
            "config.json");

    /// <summary>
    /// 加载配置。损坏时自动尝试 .bak 回滚；都失败则返回默认配置（不抛异常，
    /// 否则应用无法启动）。回滚情况通过 out 参数告知调用方以便提示用户。
    /// </summary>
    public AppConfig Load(out string? warning)
    {
        warning = null;

        lock (_lock)
        {
            if (TryRead(ConfigPath, out var config))
            {
                return config!;
            }

            if (File.Exists(ConfigPath))
            {
                // 主文件存在但读不出来 —— 尝试备份
                if (TryRead(BackupPath, out var backup))
                {
                    warning = "配置文件已损坏，已从备份恢复。";
                    return backup!;
                }

                warning = "配置文件已损坏且无可用备份，已重置为默认配置。" +
                          $"原文件保留在 {ConfigPath}.corrupt";
                TryPreserveCorrupt();
            }

            return new AppConfig();
        }
    }

    public AppConfig Load() => Load(out _);

    /// <summary>原子写入：temp → 备份原文件 → 替换。</summary>
    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_lock)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(config, JsonOptions);
            var tempPath = ConfigPath + ".tmp";

            File.WriteAllText(tempPath, json, new UTF8Encoding(false));

            if (File.Exists(ConfigPath))
            {
                // File.Replace 会原子替换并生成备份，且保留原文件属性
                File.Replace(tempPath, ConfigPath, BackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, ConfigPath);
            }
        }
    }

    private static bool TryRead(string path, out AppConfig? config)
    {
        config = null;

        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return config is not null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void TryPreserveCorrupt()
    {
        try
        {
            File.Copy(ConfigPath, ConfigPath + ".corrupt", overwrite: true);
        }
        catch
        {
            // 保留失败不影响启动
        }
    }
}

/// <summary>
/// 工作区仓库。在 ConfigStore 之上提供增删改查，每次变更立即落盘。
/// </summary>
public sealed class WorkspaceRepository
{
    private readonly ConfigStore _store;
    private AppConfig _config;

    public WorkspaceRepository(ConfigStore store)
    {
        _store = store;
        _config = LoadAndMigrate();
    }

    public AppConfig Config => _config;

    public IReadOnlyList<Workspace> Workspaces => _config.Workspaces;

    public Workspace? Current =>
        _config.CurrentWorkspaceId is { } id
            ? _config.Workspaces.FirstOrDefault(w => w.Id == id) ?? _config.Workspaces.FirstOrDefault()
            : _config.Workspaces.FirstOrDefault();

    public void Reload() => _config = LoadAndMigrate();

    private AppConfig LoadAndMigrate()
    {
        var config = _store.Load();
        if (MigrateLegacyWorkspacePaths(config))
        {
            _store.Save(config);
        }

        return config;
    }

    public void Select(Guid id)
    {
        _config.CurrentWorkspaceId = id;
        _store.Save(_config);
    }

    public void Upsert(Workspace ws)
    {
        var index = _config.Workspaces.FindIndex(w => w.Id == ws.Id);
        if (index >= 0)
        {
            _config.Workspaces[index] = ws;
        }
        else
        {
            _config.Workspaces.Add(ws);
        }

        _config.CurrentWorkspaceId = ws.Id;
        _store.Save(_config);
    }

    public bool Remove(Guid id)
    {
        var removed = _config.Workspaces.RemoveAll(w => w.Id == id) > 0;

        if (removed && _config.CurrentWorkspaceId == id)
        {
            _config.CurrentWorkspaceId = _config.Workspaces.FirstOrDefault()?.Id;
        }

        if (removed)
        {
            _store.Save(_config);
        }

        return removed;
    }

    public void SaveSettings(Action<AppConfig> mutate)
    {
        mutate(_config);
        _store.Save(_config);
    }

    /// <summary>
    /// 从 ~/.ssh/config 导入主机为工作区草稿。
    /// 已存在同名 host 的工作区会被跳过，避免重复导入。
    /// </summary>
    public List<Workspace> BuildDraftsFromSshConfig(
        IReadOnlyList<string> hosts,
        string localRootTemplate,
        string remoteRootTemplate,
        IReadOnlyDictionary<string, string>? detectedRemoteRoots = null)
    {
        var existing = _config.Workspaces
            .Select(w => w.SshHost)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var drafts = new List<Workspace>();

        foreach (var host in hosts.Where(h => !existing.Contains(h)))
        {
            var safeName = WorkspacePathMigration.SafeHostFolder(host);
            var remoteRoot = remoteRootTemplate;
            if (detectedRemoteRoots is not null &&
                (!detectedRemoteRoots.TryGetValue(host, out remoteRoot) ||
                 string.IsNullOrWhiteSpace(remoteRoot)))
            {
                continue;
            }

            var browseRoot = WorkspacePathMigration.DefaultRemoteRoot(remoteRoot, host);

            drafts.Add(new Workspace
            {
                Name = host,
                SshHost = host,
                LocalPath = Path.Combine(localRootTemplate, safeName),
                RemoteRootPath = browseRoot,
                // managed-example 预置已有 Claude 根目录，其它主机从 SSH 探测的根目录开始选择。
                RemotePath = WorkspacePathMigration.DefaultRemotePath(browseRoot, host),
                // 留空表示按主机和远端同步目录自动生成，避免同一主机的项目共用会话。
                RemoteSessionId = string.Empty,
                ClaudeCommand = WorkspacePathMigration.DefaultClaudeCommand(host),
            });
        }

        return drafts;
    }

    /// <summary>
    /// 迁移早期 Windows 版把主机名误写成远端目录的配置，
    /// managed-example 恢复为 /srv/example/claude，其它主机恢复为
    /// /srv/example 根目录。
    /// </summary>
    internal static bool MigrateLegacyWorkspacePaths(AppConfig config) =>
        WorkspacePathMigration.Apply(config);
}
