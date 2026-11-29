using System.Text.Json;
using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Persistence;
using ServicesConfigStore = ServerSync.Core.Services.ConfigStore;
using ServicesWorkspaceRepository = ServerSync.Core.Services.WorkspaceRepository;
using Xunit;

namespace ServerSync.Tests;

[CollectionDefinition("Managed host configuration", DisableParallelization = true)]
public sealed class ManagedHostConfigurationCollection { }

[Collection("Managed host configuration")]
public class ConfigStoreTests
{
    private sealed class ManagedExample : IDisposable
    {
        private readonly string? _host = Environment.GetEnvironmentVariable("SERVERSYNC_MANAGED_HOST");
        private readonly string? _root = Environment.GetEnvironmentVariable("SERVERSYNC_MANAGED_ROOT");

        public ManagedExample(bool configured = true)
        {
            Environment.SetEnvironmentVariable("SERVERSYNC_MANAGED_HOST", configured ? "managed-example" : null);
            Environment.SetEnvironmentVariable("SERVERSYNC_MANAGED_ROOT", configured ? "/srv/example" : null);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SERVERSYNC_MANAGED_HOST", _host);
            Environment.SetEnvironmentVariable("SERVERSYNC_MANAGED_ROOT", _root);
        }
    }

    [Fact]
    public void WithoutLocalProfile_NoHostIsSpecialAndExistingRuntimeKeepsItsPaths()
    {
        using var profile = new ManagedExample(false);
        WorkspacePathMigration.IsManagedHost("managed-example").Should().BeFalse();
        var ws = new Workspace { Name = "old", SshHost = "saved-alias", ClaudeCommand = "claude-managed",
            RemotePath = "/srv/example/claude/project", LocalPath = "local" };
        WorkspacePathMigration.ManagedRootFor(ws).Should().Be("/srv/example");
        WorkspacePathMigration.Apply(new AppConfig { Workspaces = [ws] });
        ws.RemotePath.Should().Be("/srv/example/claude/project");
    }

    private static WorkspaceRepoFixture NewFixture() => new();

    private sealed class WorkspaceRepoFixture : IDisposable
    {
        public ConfigStore Config { get; }
        public WorkspaceRepository Repo { get; }
        public string Dir { get; }

        public WorkspaceRepoFixture()
        {
            Dir = Path.Combine(Path.GetTempPath(), $"sscfg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Dir);
            Config = new ConfigStore(Path.Combine(Dir, "config.json"));
            Repo = new WorkspaceRepository(Config);
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { }
        }
    }

    [Fact]
    public void BuildDraftsFromSshConfig_NonManagedHostDefaultsToWorkspaceRoot()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: @"C:\Users\example-user\ServerSync",
            remoteRoot: "/srv/example");

        drafts.Should().HaveCount(1);
        var ws = drafts[0];
        ws.Name.Should().Be("example-host");
        ws.SshHost.Should().Be("example-host");
        ws.LocalPath.Should().Be(Path.Combine(@"C:\Users\example-user\ServerSync", "example-host"));

        // 非 managed-example 主机从 workspace 根目录开始，由用户再选择具体项目目录。
        ws.RemotePath.Should().Be("/srv/example");

        // ClaudeWorkingDir 留空——RemotePath 已包含它，避免 BuildRemoteCommand 二次拼接
        ws.ClaudeWorkingDir.Should().BeEmpty();
        ws.RemoteSessionId.Should().BeEmpty();
    }

    [Fact]
    public void ConfigStore_PersistsCustomTtmuxPath()
    {
        using var f = NewFixture();
        var configuredPath = @"D:\tools\ttmux\ttmux.exe";

        f.Config.Config.TtmuxPath = configuredPath;
        f.Config.Save();

        var loaded = new ConfigStore(f.Config.ConfigPath);
        loaded.Config.TtmuxPath.Should().Be(configuredPath);
    }

    [Fact]
    public void ConfigStore_PersistsDownloadBeforeExtractAndDefaultsToStoredDownload()
    {
        using var f = NewFixture();
        new SyncOptions().DownloadBeforeExtract.Should().BeTrue();
        new SyncOptions().UseScpDownload.Should().BeFalse();
        var ws = new Workspace { Name = "测试", SshHost = "host", LocalPath = "local", RemotePath = "/remote" };
        ws.Options.DownloadBeforeExtract = false;
        ws.Options.UseScpDownload = true;
        f.Repo.Upsert(ws);
        var loaded = new ConfigStore(f.Config.ConfigPath);
        loaded.Config.Workspaces.Single().Options.DownloadBeforeExtract.Should().BeFalse();
        loaded.Config.Workspaces.Single().Options.UseScpDownload.Should().BeTrue();
    }

    [Fact]
    public void SessionPaths_RememberBothSessionsAcrossRestartAndAllowOverrides()
    {
        using var f = NewFixture();
        var ws = new Workspace { Name = "测试", SshHost = "host", LocalPath = "local-a", RemotePath = "/remote-a", ClaudeSessionId = "session-a" };
        ws.RememberClaudeSessionPaths();
        ws.ClaudeSessionId = "session-b";
        ws.LocalPath = "local-b";
        ws.RemotePath = "/remote-b";
        ws.RemoteSessionId = "tmux-b";
        ws.RememberClaudeSessionPaths();
        f.Repo.Upsert(ws);

        var restored = new ConfigStore(f.Config.ConfigPath).Config.Workspaces.Single();
        restored.RestoreClaudeSessionPaths("SESSION-A").Should().BeTrue();
        restored.LocalPath.Should().Be("local-a");
        restored.RemotePath.Should().Be("/remote-a");
        restored.LocalPath = "local-a-custom";
        restored.RememberClaudeSessionPaths();
        restored.RestoreClaudeSessionPaths("session-b").Should().BeTrue();
        restored.LocalPath.Should().Be("local-b");
        restored.RemoteSessionId.Should().Be("tmux-b");
        restored.RestoreClaudeSessionPaths("session-a").Should().BeTrue();
        restored.LocalPath.Should().Be("local-a-custom");
        restored.RestoreClaudeSessionPaths("new-session").Should().BeFalse();
        restored.LocalPath.Should().Be("local-a-custom");
        restored.SshHost = "other-host";
        restored.RestoreClaudeSessionPaths("session-b").Should().BeFalse();
    }

    [Fact]
    public void BuildDraftsFromSshConfig_DefaultPathStripsTrailingSlash()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: "C:\\root",
            remoteRoot: "/srv/example/");   // 尾部斜杠

        drafts[0].RemotePath.Should().Be("/srv/example");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_BlankClaudeDirUsesWorkspaceRoot()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: "C:\\root",
            remoteRoot: "/opt/ws",
            claudeWorkingDir: "");

        drafts[0].RemotePath.Should().Be("/opt/ws");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_SkipsAlreadyImportedHosts()
    {
        using var f = NewFixture();

        // 预置一个 example-host 工作区
        f.Repo.Upsert(new Workspace
        {
            Name = "example-host",
            SshHost = "example-host",
            LocalPath = "C:\\x",
            RemotePath = "/already/set",
        });

        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host", "newserver"],
            localRoot: "C:\\root",
            remoteRoot: "/srv/example");

        drafts.Should().HaveCount(1);
        drafts[0].Name.Should().Be("newserver");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_StripsLeadingSlashesInClaudeDir()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: "C:\\root",
            remoteRoot: "/opt/ws",
            claudeWorkingDir: "/claude/");

        drafts[0].RemotePath.Should().Be("/opt/ws/claude");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_ManagedHostUsesClaudeRoot_OtherHostsUseWorkspaceRoot()
    {
        using var profile = new ManagedExample();
        using var f = NewFixture();

        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["managed-example", "example-secondary"],
            localRoot: @"C:\Users\example-user\ServerSync",
            remoteRoot: "/srv/example");

        drafts.Select(ws => ws.RemotePath).Should().Equal(
            "/srv/example/claude",
            "/srv/example");
        drafts.Select(ws => ws.LocalPath).Should().Equal(
            Path.Combine(@"C:\Users\example-user\ServerSync", "managed-example"),
            Path.Combine(@"C:\Users\example-user\ServerSync", "example-secondary"));
    }

    [Fact]
    public void BuildDraftsFromSshConfig_UsesDetectedRootPerHost()
    {
        using var profile = new ManagedExample();
        using var f = NewFixture();
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["example-host"] = "/home/developer",
            ["managed-example"] = "/home/ubuntu",
        };

        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host", "managed-example"],
            localRoot: @"C:\Users\example-user\ServerSync",
            remoteRoot: "",
            detectedRemoteRoots: roots);

        drafts.Select(ws => ws.RemoteRootPath).Should().Equal(
            "/home/developer",
            "/srv/example");
        drafts.Select(ws => ws.RemotePath).Should().Equal(
            "/home/developer",
            "/srv/example/claude");
    }

    [Fact]
    public void MigrateLegacyWorkspacePaths_RemovesImplicitClaudeSuffix()
    {
        using var profile = new ManagedExample();
        var config = new AppConfig
        {
            Workspaces =
            [
                new Workspace
                {
                    Name = "managed-example",
                    SshHost = "managed-example",
                    LocalPath = @"C:\Users\example-user\ServerSync\managed-example",
                    RemotePath = "/srv/example/managed-example",
                    ClaudeWorkingDir = "claude",
                },
                new Workspace
                {
                    Name = "example-host",
                    SshHost = "example-host",
                    LocalPath = @"C:\Users\example-user\ServerSync\example-host",
                    RemotePath = "/srv/example/example-host/claude",
                    ClaudeWorkingDir = string.Empty,
                },
            ],
        };

        WorkspaceRepository.MigrateLegacyWorkspacePaths(config).Should().BeTrue();

        config.Workspaces[0].EffectiveClaudePath
            .Should().Be("/srv/example/claude");
        config.Workspaces[0].ClaudeWorkingDir.Should().BeEmpty();
        config.Workspaces[0].ClaudeCommand.Should().Be("claude-managed");
        config.Workspaces[1].RemotePath
            .Should().Be("/srv/example");
        config.Workspaces[1].EffectiveClaudePath
            .Should().Be("/srv/example");
    }

    [Fact]
    public void MigrateLegacyWorkspacePaths_ClearsHostScopedRemoteSessionName()
    {
        var config = new AppConfig
        {
            Workspaces =
            [
                new Workspace
                {
                    Name = "managed-example",
                    SshHost = "managed-example",
                    LocalPath = @"C:\Users\example-user\ServerSync\managed-example",
                    RemotePath = "/srv/example/claude/sample-build",
                    RemoteSessionId = "managed-example",
                },
                new Workspace
                {
                    Name = "custom",
                    SshHost = "managed-example",
                    LocalPath = @"C:\Users\example-user\ServerSync\custom",
                    RemotePath = "/srv/example/claude/example-project",
                    RemoteSessionId = "my-claude-session",
                },
            ],
        };

        WorkspaceRepository.MigrateLegacyWorkspacePaths(config).Should().BeTrue();

        config.Workspaces[0].RemoteSessionId.Should().BeEmpty();
        config.Workspaces[0].EffectiveRemoteSessionId
            .Should().StartWith("serversync-managed-example-sample-build-");
        config.Workspaces[1].RemoteSessionId.Should().Be("my-claude-session");
    }

    [Fact]
    public void MigrateLegacyWorkspacePaths_RemovesGitExcludeRules()
    {
        var config = new AppConfig
        {
            Workspaces =
            [
                new Workspace
                {
                    Name = "demo",
                    SshHost = "example-host",
                    LocalPath = @"C:\demo",
                    RemotePath = "/opt/demo",
                    ExcludeRules = [".git", ".GIT/", "node_modules"],
                },
            ],
        };

        WorkspaceRepository.MigrateLegacyWorkspacePaths(config).Should().BeTrue();
        config.Workspaces[0].ExcludeRules.Should().Equal("node_modules");
    }

    [Fact]
    public void ActiveWorkspaceRepository_MigratesLegacyWorkspacePaths()
    {
        using var profile = new ManagedExample();
        var dir = Path.Combine(Path.GetTempPath(), $"ssactivecfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var config = new AppConfig
        {
            Workspaces =
            [
                new Workspace
                {
                    Name = "managed-example",
                    SshHost = "managed-example",
                    LocalPath = @"C:\Users\example-user\ServerSync\managed-example",
                    RemotePath = "/srv/example/managed-example",
                    ClaudeWorkingDir = "claude",
                },
            ],
        };

        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config));

        try
        {
            var repo = new ServicesWorkspaceRepository(new ServicesConfigStore(path));

            repo.Current!.EffectiveClaudePath
                .Should().Be("/srv/example/claude");
            repo.Current.ClaudeWorkingDir.Should().BeEmpty();

            var saved = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;
            saved.Workspaces[0].RemotePath
                .Should().Be("/srv/example/claude");
            saved.Workspaces[0].ClaudeWorkingDir.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
