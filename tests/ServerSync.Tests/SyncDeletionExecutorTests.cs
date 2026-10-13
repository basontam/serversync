using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public sealed class SyncDeletionExecutorTests
{
    [Fact]
    public async Task Apply_LocalDelete_MovesFileToTrashAndRecordsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), $"serversync-delete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "deck"));
        var file = Path.Combine(root, "deck", "old.pptx");
        File.WriteAllBytes(file, new byte[128]);
        var dbPath = Path.Combine(root, "state.db");
        var workspace = new Workspace
        {
            Name = "demo",
            SshHost = "unused",
            LocalPath = root,
            RemotePath = "/opt/workspace/demo",
        };

        try
        {
            using var store = new StateStore(dbPath);
            var change = new FileChange(
                ChangeKind.Delete,
                ChangeFlow.RemoteToLocal,
                "deck/old.pptx",
                IsDir: false,
                SourceBytes: 128);

            var applied = await new SyncDeletionExecutor().ApplyAsync(
                workspace,
                Guid.NewGuid(),
                [change],
                store,
                sshPath: "unused");

            applied.Should().Be(1);
            File.Exists(file).Should().BeFalse();
            Directory.GetFiles(
                    Path.Combine(root, ".serversync-trash"),
                    "old.pptx",
                    SearchOption.AllDirectories)
                .Should().ContainSingle();
            store.GetTrashSize(workspace.Id).Should().Be(128);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 测试清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public async Task Apply_DirectoryReplacementFailsWithoutRemovingTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), $"serversync-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "old.txt");
        File.WriteAllBytes(file, new byte[64]);
        var dbPath = Path.Combine(root, "state.db");
        var workspace = new Workspace
        {
            Name = "demo",
            SshHost = "unused",
            LocalPath = root,
            RemotePath = "/opt/workspace/demo",
        };

        try
        {
            using var store = new StateStore(dbPath);
            var change = new FileChange(
                ChangeKind.Modify,
                ChangeFlow.RemoteToLocal,
                "old.txt",
                IsDir: true,
                SourceBytes: 128,
                TargetBytes: 64)
            {
                RequiresTargetReset = true,
            };

            var action = () => new SyncDeletionExecutor().ApplyAsync(
                workspace,
                Guid.NewGuid(),
                [change],
                store,
                sshPath: "unused");

            await action.Should().ThrowAsync<IOException>();
            File.Exists(file).Should().BeTrue();
            new FileInfo(file).Length.Should().Be(64);
            store.GetTrashSize(workspace.Id).Should().Be(0);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 测试清理失败不影响断言结果。
            }
        }
    }

    [Fact]
    public void BuildRemoteDeleteCommand_UsesRootedQuotedPathAndTrash()
    {
        var workspace = new Workspace
        {
            Name = "demo",
            SshHost = "unused",
            LocalPath = @"C:\code\demo",
            RemotePath = "/opt/work space/demo",
        };

        var command = SyncDeletionExecutor.BuildRemoteDeleteCommand(
            workspace,
            "20260901-120000-abcd1234",
            "deck/old file.pptx",
            useTrash: true);

        command.Should().Contain("/opt/work space/demo/deck/old file.pptx");
        command.Should().Contain(".serversync-trash/20260901-120000-abcd1234/deck/old file.pptx");
        command.Should().Contain("mv --");
        command.Should().Contain("[ -L ");
    }

    [Fact]
    public void BuildRemoteDeleteCommand_RejectsTraversal()
    {
        var workspace = new Workspace
        {
            Name = "demo",
            SshHost = "unused",
            LocalPath = @"C:\code\demo",
            RemotePath = "/opt/demo",
        };

        var act = () => SyncDeletionExecutor.BuildRemoteDeleteCommand(
            workspace,
            "20260901-120000-abcd1234",
            "../outside.txt",
            useTrash: true);

        act.Should().Throw<ArgumentException>();
    }
}
