using System.Text.Json;
using System.Text.Json.Serialization;
using ServerSync.Core.Models;

namespace ServerSync.Core.Persistence;

/// <summary>
/// config.json 持久化：%APPDATA%\ServerSync\config.json，原子写 + .bak 回滚。
/// 对应原版 macOS 的 ConfigStore（~/Library/Application Support/...）。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ConfigPath { get; }

    public AppConfig Config { get; private set; } = new();

    public ConfigStore()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ServerSync");
        ConfigPath = Path.Combine(dir, "config.json");
        Load();
    }

    public ConfigStore(string explicitPath)
    {
        ConfigPath = explicitPath;
        Load();
    }

    /// <summary>读取。损坏时尝试 .bak，再不行则用默认值并立即回写。</summary>
    public void Load()
    {
        foreach (var candidate in new[] { ConfigPath, ConfigPath + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var json = File.ReadAllText(candidate);
                Config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();

                if (candidate == ConfigPath)
                {
                    return;   // 主文件读取成功
                }

                // 从备份恢复 → 立即回写主文件
                Save();
                return;
            }
            catch (JsonException)
            {
                continue;   // 尝试下一个候选
            }
        }

        // 全部失败 → 默认配置
        Config = new AppConfig();
    }

    /// <summary>原子写：先写 .tmp → 旧文件转 .bak → rename。任何一步失败原文件不受损。</summary>
    public void Save()
    {
        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = ConfigPath + ".tmp";
        var bak = ConfigPath + ".bak";

        var json = JsonSerializer.Serialize(Config, JsonOptions);
        File.WriteAllText(tmp, json);

        if (File.Exists(ConfigPath))
        {
            File.Copy(ConfigPath, bak, overwrite: true);
        }

        File.Move(tmp, ConfigPath, overwrite: true);
    }
}

/// <summary>
/// 工作区仓库。包装 ConfigStore，提供集合语义与 ssh config 导入。
/// </summary>
public sealed class WorkspaceRepository(ConfigStore store)
{
    private readonly ConfigStore _store = store;

    public IReadOnlyList<Workspace> Workspaces => _store.Config.Workspaces;

    /// <summary>当前选中工作区；无显式选择时取第一个。</summary>
    public Workspace? Current =>
        _store.Config.Workspaces.FirstOrDefault(
            w => w.Id == _store.Config.CurrentWorkspaceId) ??
        _store.Config.Workspaces.FirstOrDefault();

    public void Select(Guid workspaceId)
    {
        if (_store.Config.Workspaces.All(w => w.Id != workspaceId))
        {
            return;
        }

        _store.Config.CurrentWorkspaceId = workspaceId;
        _store.Save();
    }

    public void Upsert(Workspace ws)
    {
        var list = _store.Config.Workspaces;
        var index = list.FindIndex(w => w.Id == ws.Id);

        if (index >= 0)
        {
            list[index] = ws;
        }
        else
        {
            list.Add(ws);
        }

        _store.Config.CurrentWorkspaceId = ws.Id;
        _store.Save();
    }

    /// <summary>至少保留一个工作区（与原版行为一致）。</summary>
    public bool Delete(Guid workspaceId)
    {
        var list = _store.Config.Workspaces;
        if (list.Count <= 1 || list.All(w => w.Id != workspaceId))
        {
            return false;
        }

        _store.Config.Workspaces = list.Where(w => w.Id != workspaceId).ToList();

        if (_store.Config.CurrentWorkspaceId == workspaceId)
        {
            _store.Config.CurrentWorkspaceId = _store.Config.Workspaces.FirstOrDefault()?.Id;
        }

        _store.Save();
        return true;
    }

    /// <summary>
    /// 从 ~/.ssh/config 的主机别名生成工作区草稿。
    /// 已存在同名工作区的主机跳过。
    /// 远端路径 = {remoteRoot}/{<paramref name="claudeWorkingDir"/>}（默认 "claude"），
    /// 即默认 RemotePath = "/srv/example/claude" —— workspace 与 claude 工具目录合一，
    /// 不再用 host 名作为子目录（host 名仅用于 RemoteSessionId）。
    /// 已存在工作区的同名 RemotePath 跳过。
    /// </summary>
    public List<Workspace> BuildDraftsFromSshConfig(
        IReadOnlyList<string> hosts,
        string localRoot,
        string remoteRoot,
        string claudeWorkingDir = "claude")
    {
        var existing = Workspaces.Select(w => w.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var drafts = new List<Workspace>();
        var subdir = string.IsNullOrWhiteSpace(claudeWorkingDir) ? "claude" : claudeWorkingDir.Trim('/');

        foreach (var host in hosts)
        {
            if (existing.Contains(host))
            {
                continue;
            }

            var folder = host.ToLowerInvariant().Replace(' ', '-');

            drafts.Add(new Workspace
            {
                Name = host,
                SshHost = host,
                LocalPath = Path.Combine(localRoot, folder),
                // RemotePath = remoteRoot + "/" + subdir（默认 "claude"）
                // 例：remoteRoot="/srv/example" + subdir="claude" → /srv/example/claude
                RemotePath = $"{remoteRoot.TrimEnd('/')}/{subdir}",
                RemoteSessionId = $"crw-{folder}",
                // Workspace 自身的 ClaudeWorkingDir 留空——RemotePath 已包含它，避免二次拼接
                ClaudeWorkingDir = string.Empty,
            });
        }

        return drafts;
    }
}
