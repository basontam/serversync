using FluentAssertions;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Observability;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;
using Xunit.Abstractions;

namespace ServerSync.Tests;

public sealed class IncrementalSyncLiveTests(ITestOutputHelper output)
{
    [LiveSshFact]
    public async Task FirstIncrementalAfterBootstrap_TransfersChangesAndRescansClean()
    {
        await VerifyScenario(sessionCreatedAfterScan: false, upload: false);
        await VerifyScenario(sessionCreatedAfterScan: false, upload: true);
    }

    [LiveSshFact]
    public async Task ExistingInitialConflicts_RetryConfirmedPlanAndRescanClean()
    {
        await VerifyScenario(sessionCreatedAfterScan: true, upload: false);
        await VerifyScenario(sessionCreatedAfterScan: true, upload: true);
    }

    private async Task VerifyScenario(bool sessionCreatedAfterScan, bool upload)
    {
        var token = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), "serversync-incremental-" + token);
        var remoteRoot = "/tmp/serversync-incremental-" + token;
        var ws = new Workspace
        {
            Name = "增量隔离验证", SshHost = LiveSshFactAttribute.Host,
            LocalPath = Path.Combine(root, "local"), RemotePath = remoteRoot,
        };
        var runner = new ProcessRunner();
        var mutagen = ToolLocator.FindMutagen(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../runtime/mutagen/mutagen.exe")))
            ?? throw new InvalidOperationException("隔离验证需要仓库中的 Mutagen 运行时");
        var bridge = new MutagenBridge(mutagen);
        var sessionName = MutagenBridge.SessionName(ws);
        async Task Remote(string command)
        {
            var result = await runner.RunAsync(ToolLocator.FindSsh()!,
                ["-o", "BatchMode=yes", ws.SshHost, command], TimeSpan.FromSeconds(30));
            result.Success.Should().BeTrue(result.Combined);
        }

        try
        {
            await Remote($"mkdir -p '{remoteRoot}'; cd '{remoteRoot}'; " +
                "for i in 0 1 2 3 4 5 6 7 8 9; do printf 'original content' > file$i.txt; done");
            using var state = new StateStore(Path.Combine(root, "state.db"));
            var bootstrap = await new BootstrapService().PullAsync(ws, store: state);
            bootstrap.Success.Should().BeTrue(bootstrap.Error);
            var baseline = state.LoadSnapshotEntries(state.GetLatestSnapshot(ws.Id)!.Id)
                .ToDictionary(e => e.Path, StringComparer.Ordinal);

            // 首包完成后、首次创建实时会话之前，模拟 agent 更新十个文件并新增一个文件。
            if (upload)
            {
                for (var i = 0; i < 10; i++)
                {
                    await File.WriteAllTextAsync(Path.Combine(ws.LocalPath, $"file{i}.txt"), "updated local content");
                }
                await File.WriteAllTextAsync(Path.Combine(ws.LocalPath, "added.txt"), "new file");
            }
            else
            {
                await Remote($"cd '{remoteRoot}'; " +
                    "for i in 0 1 2 3 4 5 6 7 8 9; do printf 'updated remote content' > file$i.txt; done; " +
                    "printf 'new file' > added.txt");
            }
            var local = new LocalScanner().Scan(ws.LocalPath, ws.ExcludeRules, includeGitMetadata: false);
            var remote = await new RemoteScanner().ScanAsync(ws.SshHost, ws.RemotePath,
                ws.ExcludeRules, includeGitMetadata: false);
            var plan = new DiffScanner().PlanMerge(baseline, local.Entries, remote.Entries);
            plan.ModifyCount.Should().Be(10);
            plan.AddCount.Should().Be(1);
            plan.Conflicts.Should().BeEmpty();

            plan.Changes.Should().OnlyContain(change => change.Flow ==
                (upload ? ChangeFlow.LocalToRemote : ChangeFlow.RemoteToLocal));
            List<MutagenSession> sessions = [];
            if (sessionCreatedAfterScan)
            {
                // 模拟旧包第一次执行已失败，用户保留原计划再次执行。
                await bridge.CreateAsync(ws, WorkMode.Realtime);
                (await bridge.FlushAsync(sessionName)).Success.Should().BeTrue();
                sessions = await bridge.ListAsync(ws.Id);
                sessions.Single().ConflictCount.Should().Be(10);
                (await bridge.PauseAsync(sessionName)).Success.Should().BeTrue();
            }

            var execution = MutagenConflictProjector.PrepareForExecution(plan.Changes, sessions);
            var prepared = await new SyncDeletionExecutor().ApplyAsync(ws, plan.Id, execution, state);
            prepared.Should().Be(10);
            state.GetTrashSize(ws.Id).Should().Be(10 * "original content".Length);
            if (sessionCreatedAfterScan)
            {
                (await bridge.ResumeAsync(sessionName)).Success.Should().BeTrue();
            }
            else
            {
                await bridge.CreateAsync(ws, WorkMode.Realtime);
            }
            var flush = await bridge.FlushAsync(sessionName);
            flush.Success.Should().BeTrue(flush.Combined);
            var session = (await bridge.ListAsync(ws.Id)).Single();
            session.ConflictCount.Should().Be(0, "首包基线已确认单侧修改，增量必须落实该方向");
            session.Alpha.HasProblems.Should().BeFalse();
            session.Beta.HasProblems.Should().BeFalse();

            // 引擎已有共同基线后，强制重复执行原计划。第二个目标被占用，
            // 第一个已替换：精确覆盖“部分成功后失败，再重试”的事故路径。
            (await bridge.PauseAsync(sessionName)).Success.Should().BeTrue();
            if (!upload)
            {
                var lockedPath = Path.Combine(ws.LocalPath,
                    execution.Where(c => c.RequiresTargetReset).ElementAt(1).Path);
                var trashBeforeFailure = state.GetTrashSize(ws.Id);
                using (var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var retry = () => new SyncDeletionExecutor().ApplyAsync(ws, plan.Id, execution, state);
                    await retry.Should().ThrowAsync<IOException>();
                    state.GetTrashSize(ws.Id).Should().BeGreaterThan(trashBeforeFailure,
                        "必须先有一个文件成功替换，随后才触发失败");
                    foreach (var change in execution.Where(c => c.Kind == ChangeKind.Modify))
                        File.Exists(Path.Combine(ws.LocalPath, change.Path)).Should().BeTrue();
                }
                // 即便失败后恢复引擎，也不能把目标替换解释成删除。
                (await bridge.ResumeAsync(sessionName)).Success.Should().BeTrue();
                (await bridge.FlushAsync(sessionName)).Success.Should().BeTrue();
                await Remote($"cd '{remoteRoot}'; for i in 0 1 2 3 4 5 6 7 8 9; do test -f file$i.txt || exit 1; done");
                (await bridge.PauseAsync(sessionName)).Success.Should().BeTrue();
            }
            await new SyncDeletionExecutor().ApplyAsync(ws, plan.Id, execution, state);
            (await bridge.ResumeAsync(sessionName)).Success.Should().BeTrue();
            (await bridge.FlushAsync(sessionName)).Success.Should().BeTrue();

            local = new LocalScanner().Scan(ws.LocalPath, ws.ExcludeRules, includeGitMetadata: false);
            remote = await new RemoteScanner().ScanAsync(ws.SshHost, ws.RemotePath,
                ws.ExcludeRules, includeGitMetadata: false);
            EndpointAlignmentVerifier.EnsureExpectedTransfersExist(execution, local.Entries, remote.Entries);
            var paths = remote.Entries.Values.Where(e => !e.IsDir).Select(e => e.Path).ToList();
            paths.Should().HaveCount(11, "不能把两端同时丢文件误报为对齐成功");
            var localHashes = LocalScanner.HashEntries(ws.LocalPath, local.Entries, paths);
            var remoteHashes = await new RemoteScanner().HashAsync(ws.SshHost, ws.RemotePath, paths);
            localHashes.FailedPaths.Should().BeEmpty();
            remoteHashes.FailedPaths.Should().BeEmpty();
            ContentHashCoordinator.ApplyHashes(local.Entries, localHashes.Hashes);
            ContentHashCoordinator.ApplyHashes(remote.Entries, remoteHashes.Hashes);
            var rescanned = new DiffScanner().PlanMerge(baseline, local.Entries, remote.Entries);
            rescanned.Changes.Should().BeEmpty();
            rescanned.Conflicts.Should().BeEmpty();
            output.WriteLine($"已有冲突会话={sessionCreatedAfterScan}，上传={upload}：原计划重复执行后源端 11 文件完整保留，逐文件哈希一致，复扫 0 差异；下载场景另验证占用导致部分失败后重试。");
        }
        finally
        {
            // 仅清理本测试的唯一会话及 GUID 临时目录，不操作用户项目。
            var sessions = await bridge.ListAsync(ws.Id);
            if (sessions.Count > 0) { await bridge.TerminateAsync(sessionName); }
            await Remote($"rm -rf -- '{remoteRoot}'");
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }
}
