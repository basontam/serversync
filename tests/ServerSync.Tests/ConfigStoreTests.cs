using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Persistence;
using Xunit;

namespace ServerSync.Tests;

public class ConfigStoreTests
{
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
    public void BuildDraftsFromSshConfig_DefaultClaudeDir_AppendsClaudeToRemotePath()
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
        ws.LocalPath.Should().Be(@"C:\Users\example-user\ServerSync\example-host");

        // 关键：RemotePath 不再用 host 作子目录，而是用 claude
        // 这样导入即可与 Claude 工具目录合一
        ws.RemotePath.Should().Be("/srv/example/claude");

        // ClaudeWorkingDir 留空——RemotePath 已包含它，避免 BuildRemoteCommand 二次拼接
        ws.ClaudeWorkingDir.Should().BeEmpty();
        ws.RemoteSessionId.Should().Be("crw-example-host");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_AppendsClaudeToStripsTrailingSlash()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: "C:\\root",
            remoteRoot: "/srv/example/");   // 尾部斜杠

        drafts[0].RemotePath.Should().Be("/srv/example/claude");
    }

    [Fact]
    public void BuildDraftsFromSshConfig_BlankClaudeDir_FallsBackToClaude()
    {
        using var f = NewFixture();
        var drafts = f.Repo.BuildDraftsFromSshConfig(
            hosts: ["example-host"],
            localRoot: "C:\\root",
            remoteRoot: "/opt/ws",
            claudeWorkingDir: "");

        drafts[0].RemotePath.Should().Be("/opt/ws/claude");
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
}
