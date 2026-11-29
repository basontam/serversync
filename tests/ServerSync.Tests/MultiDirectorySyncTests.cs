using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using Xunit.Abstractions;
using Xunit;

namespace ServerSync.Tests;

public sealed class MultiDirectorySyncTests(ITestOutputHelper output)
{
    private static Workspace WorkspaceFor(Guid id, string local, string remote) => new()
    {
        Id = id, Name = "多目录测试", SshHost = "managed-example", LocalPath = local, RemotePath = remote,
    };

    [Fact]
    public void Identity_DependsOnDirectoriesNotClaudeSession()
    {
        var first = WorkspaceFor(Guid.NewGuid(), @"C:\project\a", "/project/a");
        var original = MutagenBridge.SessionName(first);
        first.ClaudeSessionId = Guid.NewGuid().ToString();
        MutagenBridge.SessionName(first).Should().Be(original);
        first.LocalPath = "c:/project/a/";
        first.RemotePath = "/project/a/";
        MutagenBridge.SessionName(first).Should().Be(original);
        first.RemotePath = "/project/b";
        MutagenBridge.SessionName(first).Should().NotBe(original);
    }

    [Theory]
    [InlineData(@"C:\project\a", "/other")]
    [InlineData(@"C:\project\a\child", "/other")]
    [InlineData(@"C:\other", "/project/a/child")]
    public void OverlappingPairsAreRejected(string local, string remote)
    {
        var ws = WorkspaceFor(Guid.NewGuid(), local, remote);
        var existing = new MutagenSession
        {
            Alpha = new() { Path = @"C:\project\a" },
            Beta = new() { Host = "managed-example", Path = "/project/a" },
        };
        var create = () => MutagenBridge.EnsureNoOverlappingSessions(ws, [existing]);
        create.Should().Throw<InvalidOperationException>().WithMessage("*重叠*");
    }

    [Fact]
    public void SiblingPairsAreIndependent()
    {
        var ws = WorkspaceFor(Guid.NewGuid(), @"C:\project\ab", "/project/ab");
        var existing = new MutagenSession
        {
            Alpha = new() { Path = @"C:\project\a" },
            Beta = new() { Host = "managed-example", Path = "/project/a" },
        };
        var create = () => MutagenBridge.EnsureNoOverlappingSessions(ws, [existing]);
        create.Should().NotThrow();
        MutagenBridge.SessionMatchesWorkspace(existing, ws).Should().BeFalse();
    }

    [Fact]
    public void InlineSshUserMustMatchBeforeReusingPair()
    {
        var ws = WorkspaceFor(Guid.NewGuid(), @"C:\project\a", "/project/a");
        ws.SshHost = "other@managed-example";
        var existing = new MutagenSession
        {
            Alpha = new() { Path = ws.LocalPath },
            Beta = new() { Host = "managed-example", User = "root", Path = ws.RemotePath },
        };
        MutagenBridge.SessionMatchesWorkspace(existing, ws).Should().BeFalse();
    }

    [LiveSshFact]
    public async Task TwoDirectories_KeepWatchingAcrossSelectionAndClientRestart_RespectPause()
    {
        var token = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), "serversync-multi-" + token);
        var remoteRoot = "/tmp/serversync-multi-" + token;
        var id = Guid.NewGuid();
        var a = WorkspaceFor(id, Path.Combine(root, "a"), remoteRoot + "/a");
        var b = WorkspaceFor(id, Path.Combine(root, "b"), remoteRoot + "/b");
        a.SshHost = b.SshHost = LiveSshFactAttribute.Host;
        var runner = new ProcessRunner();
        var mutagen = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../runtime/mutagen/mutagen.exe"));
        var bridge = new MutagenBridge(mutagen);
        async Task Remote(string command)
        {
            var result = await runner.RunAsync(ToolLocator.FindSsh()!,
                ["-o", "BatchMode=yes", a.SshHost, command], TimeSpan.FromSeconds(30));
            result.Success.Should().BeTrue(result.Combined);
        }
        async Task WaitFor(string path, string content)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!timeout.IsCancellationRequested)
            {
                if (File.Exists(path) && await File.ReadAllTextAsync(path) == content) return;
                await Task.Delay(500, timeout.Token);
            }
            throw new TimeoutException("后台同步未到达目标内容：" + path);
        }
        try
        {
            Directory.CreateDirectory(a.LocalPath);
            Directory.CreateDirectory(b.LocalPath);
            await Remote($"mkdir -p '{a.RemotePath}' '{b.RemotePath}'; printf initial > '{a.RemotePath}/result.txt'; printf initial > '{b.RemotePath}/result.txt'");
            // 保留旧版命名，验证升级不会终止原会话或丢弃其共同基线。
            var legacyName = "serversync-" + id.ToString("N")[..8];
            var legacyArgs = MutagenBridge.BuildCreateArgs(a, WorkMode.Realtime);
            legacyArgs[legacyArgs.IndexOf("--name") + 1] = legacyName;
            (await runner.RunAsync(mutagen, legacyArgs, TimeSpan.FromMinutes(2))).Success.Should().BeTrue();
            (await bridge.FlushAsync(legacyName)).Success.Should().BeTrue();
            (await bridge.ReconcilePairAsync(b, WorkMode.Realtime)).Should().BeEmpty();
            var bName = await bridge.CreateAsync(b, WorkMode.Realtime);
            (await bridge.FlushAsync(bName)).Success.Should().BeTrue();
            (await bridge.ListAsync(id)).Should().HaveCount(2);
            var aIdentifier = (await bridge.ListForPairAsync(a)).Single().Identifier;

            await Remote($"printf updated-a > '{a.RemotePath}/result.txt'; printf updated-b > '{b.RemotePath}/result.txt'");
            // 不调用 flush，确认未选中的 A 也由后台监视自动下载。
            await WaitFor(Path.Combine(a.LocalPath, "result.txt"), "updated-a");
            await WaitFor(Path.Combine(b.LocalPath, "result.txt"), "updated-b");

            var restarted = new MutagenBridge(mutagen);
            await restarted.StartDaemonAsync();
            (await restarted.ReconcilePairAsync(a, WorkMode.Realtime)).Single().Identifier.Should().Be(aIdentifier);
            using var store = new StateStore(Path.Combine(root, "state.db"));
            await using var monitor = new SessionMonitor(restarted, store);
            var statuses = (await monitor.PollOnceAsync()).Where(s => s.WorkspaceId == id).ToList();
            statuses.Should().HaveCount(2);
            statuses.Should().OnlyContain(s => !string.IsNullOrEmpty(s.LocalPath) && !string.IsNullOrEmpty(s.RemotePath));

            (await restarted.PauseAsync(legacyName)).Success.Should().BeTrue();
            await restarted.ReconcilePairAsync(b, WorkMode.Realtime);
            (await restarted.ReconcilePairAsync(a, WorkMode.Realtime)).Single().Paused.Should().BeTrue();
            await Remote($"printf paused-a > '{a.RemotePath}/result.txt'; printf still-live-b > '{b.RemotePath}/result.txt'");
            await WaitFor(Path.Combine(b.LocalPath, "result.txt"), "still-live-b");
            (await File.ReadAllTextAsync(Path.Combine(a.LocalPath, "result.txt"))).Should().Be("updated-a");
            output.WriteLine("同工作区两目录后台自动同步通过；旧会话 ID 和基线保留；客户端重建后仍可监控两目录；A 暂停不影响 B，切换不会恢复 A。");
        }
        finally
        {
            foreach (var session in await bridge.ListAsync(id))
                await bridge.TerminateAsync(MutagenBridge.SessionTarget(session));
            // 仅清理本测试生成的 GUID 临时目录。
            await Remote($"rm -rf -- '{remoteRoot}'");
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
