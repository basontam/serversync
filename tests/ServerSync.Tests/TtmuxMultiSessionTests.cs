using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Terminal;
using Xunit;

namespace ServerSync.Tests;

public class TtmuxMultiSessionTests
{
    [Theory]
    [InlineData("target 56", "serversync-client:abc", true)]
    [InlineData("target-other 56", "serversync-client:abc", false)]
    [InlineData("target 56", "serversync-client:abc2", false)]
    [InlineData("target 71", "serversync-client:abc", false)]
    [InlineData("Project A--01234567-89ab-4cde-8fab-0123456789ab 56", "serversync-client:abc", true)]
    [InlineData("Project A--01234567-89ab-4cde-8fab-0123456789ac 56", "serversync-client:abc", false)]
    public async Task AttachmentProof_MatchesOnlyExactSessionAndTaggedClientParent(string client, string marker, bool expected)
    {
        if (!File.Exists("/bin/sh")) { return; } // The probe runs on the POSIX host, not Windows.
        var dir = Directory.CreateTempSubdirectory("ttmux-probe-");
        try
        {
            var cmdline = Path.Combine(dir.FullName, "cmdline");
            await File.WriteAllBytesAsync(cmdline, Encoding.UTF8.GetBytes("sh\0-c\0tmux ...\0" + marker + "\0"));
            var probe = TtmuxLauncher.AttachmentProbe("target", "abc", "01234567-89ab-4cde-8fab-0123456789ab")
                .Replace("\"/proc/$parent/cmdline\"", TtmuxLauncher.Q(cmdline));
            var fixture = $"tmux() {{ printf '%s\\n' {TtmuxLauncher.Q(client)}; }}; " +
                "ps() { [ \"$*\" = '-o ppid= -p 56' ] && printf ' 99\\n'; }; sleep() { :; }; ";
            var result = await new ServerSync.Core.Platform.ProcessRunner().RunAsync("/bin/sh", ["-c", fixture + probe]);
            result.Success.Should().Be(expected);
            result.StdOut.Trim().Should().Be(expected ? "attached:abc" : "");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static Task Serve(string name, int requests, CancellationToken ct, Func<string?, JsonElement, object> reply) =>
        Task.WhenAll(Enumerable.Range(0, requests).Select(async _ =>
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await pipe.WaitForConnectionAsync(ct);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var request = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            var root = request.RootElement;
            var result = reply(root.GetProperty("method").GetString(), root);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { id = root.GetProperty("id").GetInt64(), result }));
        }));

    [Fact]
    public async Task RunningTtmux_OpensDifferentSessionsAndReusesOnlySameSession()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runs = new List<JsonElement>();
        var server = Serve(pipeName, 9, timeout.Token, (method, root) =>
        {
            if (method == "ping") { return "pong"; }
            if (method == "run_workspace")
            {
                runs.Add(root.GetProperty("params").Clone());
                return new { delivered = true };
            }
            return "ok";
        });
        // 若误启动第二个 exe，此不存在的路径会让测试失败。
        var checkedTokens = new HashSet<string>();
        var launcher = new TtmuxLauncher("不存在的-ttmux.exe", new TtmuxPipeClient(pipeName),
            verifyAttachment: (_, token, _) =>
            {
                checkedTokens.Add(token).Should().BeTrue();
                runs[^1].GetProperty("cmd").GetString().Should().Contain("serversync-client:" + token);
                return Task.FromResult(checkedTokens.Count < 3);
            });
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local", RemotePath = "/same-project", ClaudeSessionId = "session-a" };
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        ws.ClaudeSessionId = "session-b";
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        ws.ClaudeSessionId = "session-a";
        var missed = await launcher.OpenClaudeAsync(ws, timeout.Token);
        missed.Success.Should().BeFalse();
        missed.Unconfirmed.Should().BeTrue();
        await server;

        runs.Should().HaveCount(3);
        runs[0].GetProperty("name").GetString().Should().NotBe(runs[1].GetProperty("name").GetString());
        runs[0].GetProperty("name").GetString().Should().Be(runs[2].GetProperty("name").GetString());
        runs.Should().OnlyContain(run => run.GetProperty("reuse").GetBoolean());
        runs.Should().OnlyContain(run => run.GetProperty("cwd").GetString() == "");
        runs.Should().OnlyContain(run => run.GetProperty("workspaceDirectory").GetString() == ws.EffectiveClaudePath);
        runs[0].GetProperty("claudeSessionId").GetString().Should().Be("session-a");
        runs[1].GetProperty("claudeSessionId").GetString().Should().Be("session-b");
        runs[0].GetProperty("cmd").GetString().Should().Contain("session-a");
        runs[1].GetProperty("cmd").GetString().Should().Contain("session-b");
    }

    [Fact]
    public async Task AlreadyConnected_RechecksOriginalClientOrReturnsUnconfirmed()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var deliveries = 0;
        var server = Serve(pipeName, 12, timeout.Token, (method, _) =>
        {
            if (method == "ping") { return "pong"; }
            if (method == "run_workspace" && ++deliveries != 2)
                return new { warning = "当前终端已连接远端，请先退出连接再切换任务" };
            return "ok";
        });
        var ws = new Workspace { Name = pipeName, SshHost = "fixture-host", LocalPath = "", RemotePath = "/old", ClaudeSessionId = "session-a" };
        var verified = new List<string>();
        var launcher = new TtmuxLauncher("不存在的-ttmux.exe", new TtmuxPipeClient(pipeName),
            verifyAttachment: (_, token, _) => { verified.Add(token); return Task.FromResult(verified.Count < 3); });
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Unconfirmed.Should().BeTrue();
        verified.Should().BeEmpty();
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        ws.RemotePath = "/changed-sync-path";
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Unconfirmed.Should().BeTrue();
        await server;
        verified.Should().HaveCount(3);
        verified.Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task RestoredClient_VerifiesChallengeReportedByTtmux()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        var restoredToken = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = Serve(pipeName, 3, timeout.Token, (method, _) => method switch
        {
            "ping" => "pong",
            "run_workspace" => new { warning = "当前终端已连接远端", clientToken = restoredToken },
            _ => "ok",
        });
        var ws = new Workspace { Name = pipeName, SshHost = "fixture", LocalPath = "", RemotePath = "", ClaudeSessionId = "session-a" };
        var launcher = new TtmuxLauncher("不存在的-ttmux.exe", new TtmuxPipeClient(pipeName),
            verifyAttachment: (_, token, _) => Task.FromResult(token == restoredToken));
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        await server;
    }

    [Fact]
    public void EmptySyncPaths_UseRemoteHomeWithoutCreatingEmptyDirectory()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "", RemotePath = "", ClaudeSessionId = "session-a" };
        var command = TtmuxLauncher.BuildRemoteCommand(ws);
        command.Should().Contain("--resume").And.Contain("session-a");
        command.Should().NotContain("mkdir -p");
        command.Should().Contain("$HOME");
    }

    [Fact]
    public void SameClaudeSession_DoesNotChangeWorkspaceWhenSyncDirectoryChanges()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local-a", RemotePath = "/sync-a", ClaudeSessionId = "session-a" };
        var name = TtmuxLauncher.ClaudeWorkspaceName(ws);
        var remoteName = System.Text.RegularExpressions.Regex.Match(
            TtmuxLauncher.BuildRemoteCommand(ws), @"serversync-host-claude-[a-f0-9]{12}").Value;
        remoteName.Should().NotBeEmpty();
        ws.LocalPath = "local-b";
        ws.RemotePath = "/sync-b";
        TtmuxLauncher.ClaudeWorkspaceName(ws).Should().Be(name);
        TtmuxLauncher.BuildRemoteCommand(ws).Should().Contain(remoteName);
    }

    [Fact]
    public async Task PipeResponseTimeout_ReturnsUsefulErrorWithoutClosingSessions()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = pipe.WaitForConnectionAsync();
        var call = new TtmuxPipeClient(pipeName).CallAsync("run_workspace",
            timeout: TimeSpan.FromMilliseconds(250));
        await accept;
        var error = await Assert.ThrowsAsync<TtmuxException>(async () => await call);
        error.Message.Should().Contain("run_workspace").And.Contain("现有会话未被关闭");
    }

    [Fact]
    public void SessionNames_DistinguishClaudeSessionsAndIgnoreSyncPathForKnownId()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local", RemotePath = "/project-a", ClaudeSessionId = "session-a" };
        var localA = TtmuxLauncher.ClaudeWorkspaceName(ws);
        var remoteA = TtmuxLauncher.BuildRemoteCommand(ws);
        ws.ClaudeSessionId = "session-b";
        TtmuxLauncher.ClaudeWorkspaceName(ws).Should().NotBe(localA);
        TtmuxLauncher.BuildRemoteCommand(ws).Should().NotBe(remoteA);
        ws.ClaudeSessionId = "session-a";
        TtmuxLauncher.ClaudeWorkspaceName(ws).Should().Be(localA);
        ws.RemotePath = "/project-b";
        TtmuxLauncher.ClaudeWorkspaceName(ws).Should().Be(localA);
        ws.ClaudeSessionId = "";
        var newSessionAtB = TtmuxLauncher.ClaudeWorkspaceName(ws);
        ws.RemotePath = "/project-a";
        TtmuxLauncher.ClaudeWorkspaceName(ws).Should().NotBe(newSessionAtB);
    }

    [Fact]
    public void ClaudeUk_ResumesTheSelectedUuidThroughTheHostLauncher()
    {
        const string selected = "01234567-89ab-4cde-8fab-0123456789ab";
        var source = new Workspace { Name = "uk", SshHost = "host", ClaudeCommand = "claudeuk",
            RemoteRootPath = "/srv/shared", RemotePath = "/srv/shared/other", LocalPath = "" };
        var launch = TtmuxLauncher.PrepareClaudeLaunch(source, selected,
            new ClaudeSessionInfo(selected, DateTimeOffset.UtcNow, WorkingDirectory: "/workspace/team/project"));
        launch.EffectiveClaudePath.Should().Be("/srv/shared/team/project");
        TtmuxLauncher.BuildClaudeLaunchCommand(launch.ClaudeCommand, launch.ClaudeSessionId)
            .Should().Be($"exec 'claudeuk' --resume '{selected}'");
        TtmuxLauncher.BuildRemoteCommand(launch).Should().Contain("attach-session").And.Contain(selected);
    }

    [Fact]
    public void PrepareLaunch_UsesHistoryWithoutAnySyncDirectory()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "", RemotePath = "" };
        var session = new ClaudeSessionInfo("session-b", DateTimeOffset.UtcNow, "会话 B", "/agent-project");
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, session.Id, session);
        launch.RemotePath.Should().Be("/agent-project");
        launch.LocalPath.Should().BeEmpty();
        TtmuxLauncher.BuildRemoteCommand(launch).Should().Contain("session-b").And.Contain("/agent-project");
        ws.ClaudeSessionId.Should().BeEmpty();
        ws.RemotePath.Should().BeEmpty();
        ws.ClaudeSessionPaths.Should().BeEmpty();
    }

    [Fact]
    public void PrepareLaunch_DoesNotOverwriteAnotherSessionsSyncConfiguration()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local-a", RemotePath = "/sync-a", ClaudeSessionId = "session-a" };
        ws.RememberClaudeSessionPaths();
        var saved = JsonSerializer.Serialize(ws);
        var session = new ClaudeSessionInfo("session-b", DateTimeOffset.UtcNow, WorkingDirectory: "/agent-b");
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, session.Id, session);
        launch.ClaudeSessionId.Should().Be("session-b");
        launch.RemotePath.Should().Be("/agent-b");
        launch.LocalPath.Should().BeEmpty();
        JsonSerializer.Serialize(ws).Should().Be(saved);
        ws.RestoreClaudeSessionPaths("session-a").Should().BeTrue();
        ws.LocalPath.Should().Be("local-a");
        ws.RemotePath.Should().Be("/sync-a");
    }

    [Fact]
    public void PrepareLaunch_MissingHistoryUsesOnlyMatchingSessionsRememberedPaths()
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local-b", RemotePath = "/sync-b", ClaudeSessionId = "session-b" };
        ws.RememberClaudeSessionPaths();
        ws.ClaudeSessionId = "session-a";
        ws.LocalPath = "local-a";
        ws.RemotePath = "/sync-a";
        ws.RememberClaudeSessionPaths();
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, "session-b");
        launch.LocalPath.Should().Be("local-b");
        launch.RemotePath.Should().Be("/sync-b");
        ws.ClaudeSessionId.Should().Be("session-a");
    }

    [Theory]
    [InlineData("/browse-root", "/browse-root")]
    [InlineData("", "")]
    public void PrepareLaunch_UnknownIdDoesNotUsePreviousSessionsSyncDirectory(string root, string expected)
    {
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local-a", RemotePath = "/sync-a", ClaudeSessionId = "session-a", RemoteRootPath = root };
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, "session-b",
            new ClaudeSessionInfo("session-a", DateTimeOffset.UtcNow, WorkingDirectory: "/sync-a"));
        launch.LocalPath.Should().BeEmpty();
        launch.RemotePath.Should().Be(expected);
        TtmuxLauncher.BuildRemoteCommand(launch).Should().NotContain("/sync-a");
    }

    [Theory]
    [InlineData("/workspace", "/srv/example")]
    [InlineData("/workspace/claude/project", "/srv/example/claude/project")]
    public void PrepareLaunch_MapsManagedHostContainerCwdToHostMount(string container, string host)
    {
        var ws = new Workspace { Name = "服务器", SshHost = "fixture-host", LocalPath = "", RemotePath = "",
            RemoteRootPath = "/srv/example", ClaudeCommand = "claude-managed" };
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, "session-b",
            new ClaudeSessionInfo("session-b", DateTimeOffset.UtcNow, WorkingDirectory: container));
        launch.RemotePath.Should().Be(host);
    }
}
