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
            "1700000010.0000000000\t11111111-1111-4111-8111-111111111111.jsonl\n" +
            "1700000020.5000000000\t22222222-2222-4222-8222-222222222222.jsonl\n" +
            "1700000000.0000000000\t11111111-1111-4111-8111-111111111111.jsonl\n" +
            "not-a-time\tignored.jsonl\n" +
            "1700000030.0000000000\tignored.txt\n";

        var sessions = ClaudeSessionService.Parse(output);

        sessions.Select(session => session.Id)
            .Should().Equal("22222222-2222-4222-8222-222222222222", "11111111-1111-4111-8111-111111111111");
        sessions[0].LastModifiedUtc
            .Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1700000020500));
    }

    [Fact]
    public void BuildListCommand_UsesContainerHomeAndExcludesSubagents()
    {
        var command = ClaudeSessionService.BuildListCommand();

        command.Should().Contain("/usr/local/bin/run-managed-claude");
        command.Should().Contain("sudo -n");
        command.Should().Contain("CLAUDE_CONFIG_DIR");
        command.Should().Contain("subagents");
        command.Length.Should().BeLessThan(30000);
        command.Should().Contain("ai-title");
    }

    [Fact]
    public async Task EmbeddedCommand_ReadsOnlyTheFixtureConfigDirectory()
    {
        if (!File.Exists("/bin/sh")) { return; }
        const string id = "22222222-2222-4222-8222-222222222222";
        var root = Directory.CreateTempSubdirectory("session-picker-");
        try
        {
            var project = root.CreateSubdirectory("projects/team's space");
            await File.WriteAllTextAsync(Path.Combine(project.FullName, id + ".jsonl"),
                """{"type":"custom-title","customTitle":"Named in Claude"}""");
            var command = ClaudeSessionService.BuildListCommand()
                .Replace("/usr/local/bin/run-managed-claude", "/nonexistent/fixture-wrapper");
            var result = await new ServerSync.Core.Platform.ProcessRunner().RunAsync("/usr/bin/env",
                ["HOME=" + root.FullName, "CLAUDE_CONFIG_DIR=" + root.FullName, "/bin/sh", "-c", command]);
            result.Success.Should().BeTrue(result.StdErr);
            var session = ClaudeSessionService.Parse(result.StdOut).Should().ContainSingle().Subject;
            session.Id.Should().Be(id);
            session.Title.Should().Be("Named in Claude");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Parse_ReadsSummaryAndWorkingDirectoryFromMetadata()
    {
        var output =
            "{\"id\":\"33333333-3333-4333-8333-333333333333\",\"mtime\":1700000020.5," +
            "\"summary\":\"修复远端会话恢复\",\"cwd\":\"/workspace/project\"}\n";

        var session = ClaudeSessionService.Parse(output).Single();

        session.Id.Should().Be("33333333-3333-4333-8333-333333333333");
        session.Title.Should().Be("修复远端会话恢复");
        session.Summary.Should().BeNull();
        session.WorkingDirectory.Should().Be("/workspace/project");
        session.DisplayName.Should().Contain("修复远端会话恢复");
        session.DetailText.Should().Contain("33333333-3333-4333-8333-333333333333");
    }

    [Fact]
    public void IdOnlyRows_SearchAliasesAndShowExcerptNotTitleAsSummary()
    {
        const string json = """{"id":"33333333-3333-4333-8333-333333333333","mtime":1700000020,"summary":"October report","conversationExcerpt":"Review the receipts","aliases":["workspace-old"],"hasHistory":false}""";
        var row = ClaudeSessionService.Parse(json).Single();
        row.HasTranscript.Should().BeFalse();
        row.Matches("workspace-old").Should().BeTrue();
        row.Matches("receipts").Should().BeTrue();
        row.PreviewText.Should().Contain("摘录").And.NotContain(row.TitleText);
        ClaudeSessionService.Parse("12\tnot-a-uuid.jsonl").Should().BeEmpty();
    }

    [Fact]
    public void ConfirmingUnknownBindingPreservesPreviousPairWithoutAssigningItToNewId()
    {
        var ws = new ServerSync.Core.Models.Workspace { Name = "test", SshHost = "host", LocalPath = "old", RemotePath = "/old", ClaudeSessionId = "a" };
        ws.ConfirmClaudeBinding("b");
        ws.ClaudeSessionId.Should().Be("b");
        ws.SessionPathsPending.Should().BeTrue();
        ws.RememberClaudeSessionPaths();
        ws.ClaudeSessionPaths.Keys.Should().Equal("a");
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, "b");
        launch.RemotePath.Should().NotBe("/old");
        ws.ConfirmClaudeBinding("a");
        ws.SessionPathsPending.Should().BeFalse();
        ws.RemotePath.Should().Be("/old");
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
