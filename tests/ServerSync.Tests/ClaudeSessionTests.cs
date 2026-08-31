using FluentAssertions;
using ServerSync.Core.Terminal;
using Xunit;

namespace ServerSync.Tests;

public class ClaudeSessionTests
{
    [Fact]
    public void Parse_OrdersByModificationTimeAndDeduplicatesIds()
    {
        var output =
            "1700000010.0000000000\tolder.jsonl\n" +
            "1700000020.5000000000\tnewer.jsonl\n" +
            "1700000000.0000000000\tolder.jsonl\n" +
            "not-a-time\tignored.jsonl\n" +
            "1700000030.0000000000\tignored.txt\n";

        var sessions = ClaudeSessionService.Parse(output);

        sessions.Select(session => session.Id)
            .Should().Equal("newer", "older");
        sessions[0].LastModifiedUtc
            .Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1700000020500));
    }

    [Fact]
    public void BuildListCommand_UsesContainerHomeAndExcludesSubagents()
    {
        var command = ClaudeSessionService.BuildListCommand();

        command.Should().Contain("/usr/local/bin/run-managed-claude");
        command.Should().Contain("sudo -n");
        command.Should().Contain("$HOME/.claude/projects");
        command.Should().Contain("! -path '*/subagents/*'");
        command.Should().Contain("ai-title");
    }

    [Fact]
    public void Parse_ReadsSummaryAndWorkingDirectoryFromMetadata()
    {
        var output =
            "{\"id\":\"session-1\",\"mtime\":1700000020.5," +
            "\"summary\":\"修复远端会话恢复\",\"cwd\":\"/workspace/project\"}\n";

        var session = ClaudeSessionService.Parse(output).Single();

        session.Id.Should().Be("session-1");
        session.Summary.Should().Be("修复远端会话恢复");
        session.WorkingDirectory.Should().Be("/workspace/project");
        session.DisplayName.Should().Contain("修复远端会话恢复");
        session.DetailText.Should().Contain("session-1");
    }

    [Fact]
    public void FindBestMatch_RequiresExactClaudeWorkingDirectory()
    {
        var older = new ClaudeSessionInfo(
            "older", DateTimeOffset.FromUnixTimeSeconds(10), "旧会话", "/workspace/project");
        var newer = new ClaudeSessionInfo(
            "newer", DateTimeOffset.FromUnixTimeSeconds(20), "新会话", "/workspace/project/");
        var sessions = new[] { older, newer };

        ClaudeSessionService.FindBestMatch(sessions, "/workspace/project")
            .Should().Be(newer);
        ClaudeSessionService.FindBestMatch(sessions, "/workspace/project/subdir")
            .Should().BeNull();
    }
}
