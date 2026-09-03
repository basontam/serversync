using FluentAssertions;
using ServerSync.Core.Git;
using ServerSync.Core.Models;
using Xunit;

namespace ServerSync.Tests;

public class GitHistoryBridgeTests
{
    [Fact]
    public void ParseRepositoryState_ReadsCleanBranchAndHead()
    {
        var state = GitHistoryBridge.ParseRepositoryState(
            "notice from ssh\nrepo:1\nbranch:feat/remote\nhead:abcdef1234567890\ndirty:0\n");

        state.IsRepository.Should().BeTrue();
        state.Branch.Should().Be("feat/remote");
        state.Head.Should().Be("abcdef1234567890");
        state.HasHead.Should().BeTrue();
        state.IsDetached.Should().BeFalse();
        state.IsDirty.Should().BeFalse();
    }

    [Fact]
    public void ParseRepositoryState_RecognizesDetachedAndDirty()
    {
        var state = GitHistoryBridge.ParseRepositoryState(
            "repo:1\nbranch:DETACHED\nhead:abcdef\ndirty:1\n");

        state.IsRepository.Should().BeTrue();
        state.IsDetached.Should().BeTrue();
        state.IsDirty.Should().BeTrue();
        state.HasHead.Should().BeTrue();
    }

    [Fact]
    public void ParseRepositoryState_RecognizesMissingRepository()
    {
        var state = GitHistoryBridge.ParseRepositoryState("repo:0\n");

        state.IsRepository.Should().BeFalse();
        state.HasHead.Should().BeFalse();
        state.Branch.Should().BeEmpty();
    }

    [Fact]
    public void BuildRemoteInspectionCommand_QuotesPathAndChecksUntrackedFiles()
    {
        var command = GitHistoryBridge.BuildRemoteInspectionCommand("/opt/a project");

        command.Should().Contain("git -C '/opt/a project'");
        command.Should().Contain("status --porcelain=v1 --untracked-files=all");
        command.Should().Contain("repo:0");
        command.Should().Contain("dirty:1");
    }

    [Fact]
    public void BuildRemoteInspectionCommand_ExpandsHomePathWithoutQuotingAwayHome()
    {
        var command = GitHistoryBridge.BuildRemoteInspectionCommand("~/workspace/project");

        command.Should().Contain("\"$HOME/\"");
        command.Should().NotContain("'~/workspace/project'");
    }

    [Fact]
    public void BuildRemoteImportCommandUsesFastForwardAndExpectedHead()
    {
        var command = GitHistoryBridge.BuildRemoteImportCommand(
            "/opt/ws", "/tmp/history.bundle", "main", "abcdef123456");

        command.Should().Contain("fetch --force '/tmp/history.bundle'");
        command.Should().Contain("merge --ff-only");
        command.Should().Contain("abcdef123456");
        command.Should().Contain("refs/remotes/serversync-local/main");
    }

    [Fact]
    public void BuildWorktreeExcludeRulesAlwaysKeepsGitOutOfFileSync()
    {
        Workspace.BuildWorktreeExcludeRules([".git", ".GIT/", "node_modules"])
            .Count(rule => rule.Equals(".git", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1);
    }
}
