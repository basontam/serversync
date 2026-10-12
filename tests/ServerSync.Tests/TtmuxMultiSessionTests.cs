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
    [Fact]
    public async Task RunningTtmux_OpensDifferentSessionsAndReusesOnlySameSession()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runs = new List<JsonElement>();
        var server = Task.Run(async () =>
        {
            // 三次启动，每次 ping、run_workspace、select_workspace 各一个连接。
            for (var i = 0; i < 9; i++)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(timeout.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var request = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
                var method = request.RootElement.GetProperty("method").GetString();
                object result = "ok";
                if (method == "ping") { result = "pong"; }
                if (method == "run_workspace")
                {
                    runs.Add(request.RootElement.GetProperty("params").Clone());
                    result = new { delivered = true };
                }
                await writer.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = request.RootElement.GetProperty("id").GetInt64(), result,
                }));
            }
        }, timeout.Token);
        // 若误启动第二个 exe，此不存在的路径会让测试失败。
        var launcher = new TtmuxLauncher("不存在的-ttmux.exe", new TtmuxPipeClient(pipeName));
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "local", RemotePath = "/same-project", ClaudeSessionId = "session-a" };
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        ws.ClaudeSessionId = "session-b";
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        ws.ClaudeSessionId = "session-a";
        (await launcher.OpenClaudeAsync(ws, timeout.Token)).Success.Should().BeTrue();
        await server;

        runs.Should().HaveCount(3);
        runs[0].GetProperty("name").GetString().Should().NotBe(runs[1].GetProperty("name").GetString());
        runs[0].GetProperty("name").GetString().Should().Be(runs[2].GetProperty("name").GetString());
        runs.Should().OnlyContain(run => run.GetProperty("reuse").GetBoolean());
        runs.Should().OnlyContain(run => run.GetProperty("cwd").GetString() == "");
        runs[0].GetProperty("cmd").GetString().Should().Contain("session-a");
        runs[1].GetProperty("cmd").GetString().Should().Contain("session-b");
    }

    [Fact]
    public async Task KnownSession_AlreadyConnectedKeepsExistingConnectionAfterSyncPathChange()
    {
        var pipeName = "ttmux-test-" + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(timeout.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var request = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
                var method = request.RootElement.GetProperty("method").GetString();
                object result = method == "ping" ? "pong" : method == "run_workspace"
                    ? new { warning = "当前终端已连接远端，请先退出连接再切换任务" } : "ok";
                await writer.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = request.RootElement.GetProperty("id").GetInt64(), result,
                }));
            }
        }, timeout.Token);
        var ws = new Workspace { Name = "服务器", SshHost = "host", LocalPath = "", RemotePath = "/changed-sync-path", ClaudeSessionId = "session-a" };
        var launcher = new TtmuxLauncher("不存在的-ttmux.exe", new TtmuxPipeClient(pipeName));
        var result = await launcher.OpenClaudeAsync(ws, timeout.Token);
        await server;
        result.Success.Should().BeTrue();
        result.Message.Should().Contain("沿用已打开的远端连接");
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
    public void PrepareLaunch_MapsManagedContainerCwdToHostMount(string container, string host)
    {
        var ws = new Workspace { Name = "服务器", SshHost = "managed-example", LocalPath = "", RemotePath = "" };
        var launch = TtmuxLauncher.PrepareClaudeLaunch(ws, "session-b",
            new ClaudeSessionInfo("session-b", DateTimeOffset.UtcNow, WorkingDirectory: container));
        launch.RemotePath.Should().Be(host);
    }
}
