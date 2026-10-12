using FluentAssertions;
using Microsoft.Data.Sqlite;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using Xunit;

namespace ServerSync.Tests;

public class StateStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly StateStore _store;
    private readonly Guid _ws = Guid.NewGuid();

    public StateStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"sstest-{Guid.NewGuid():N}.db");
        _store = new StateStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        try
        {
            File.Delete(_dbPath);
            File.Delete(_dbPath + "-wal");
            File.Delete(_dbPath + "-shm");
        }
        catch
        {
            // 测试清理失败不影响结果
        }
    }

    private static Entry F(string path, long size = 100, long mtime = 1_788_000_000_000) =>
        new(path, false, size, mtime);

    // ---------- 活动流 ----------

    [Fact]
    public void PathChange_InvalidatesBaselineButPreservesHistoricalEntries()
    {
        var id = _store.CreateSnapshot(_ws, [F("old-project.txt")], purpose: "baseline");
        _store.GetLatestSnapshot(_ws).Should().NotBeNull();
        _store.InvalidateSnapshotsForPathChange(_ws);
        _store.GetLatestSnapshot(_ws).Should().BeNull();
        _store.LoadSnapshotEntries(id).Should().ContainSingle();
        _store.CreateSnapshot(_ws, [F("new-project.txt")], purpose: "baseline");
        _store.GetLatestSnapshot(_ws).Should().NotBeNull();
    }

    [Fact]
    public void ConnectionCheck_PersistsAndSeparatesEndpoints()
    {
        var checkedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_788_000_000_000);
        var health = new WorkspaceHealth(true, true, "原始登录输出", "已登录",
            ConnectionHealth.Healthy, [new HealthCheckItem("SSH 连接", true, "server")]);
        _store.SaveConnectionCheck("目标一", new SavedConnectionCheck(checkedAt, health));

        using var reopened = new StateStore(_dbPath);
        var restored = reopened.GetConnectionCheck("目标一")!;
        restored.CheckedAt.Should().Be(checkedAt);
        restored.Health.Health.Should().Be(ConnectionHealth.Healthy);
        restored.Health.Items.Should().ContainSingle().Which.Detail.Should().Be("server");
        restored.Health.AuthOutput.Should().BeEmpty();
        reopened.GetConnectionCheck("目标二").Should().BeNull();

        reopened.SaveConnectionCheck("目标一", new SavedConnectionCheck(checkedAt.AddMinutes(1),
            health with { SshOk = false, Health = ConnectionHealth.Unavailable }));
        reopened.GetConnectionCheck("目标一")!.Health.SshOk.Should().BeFalse();
    }

    [Fact]
    public void Activity_AppendAndRead()
    {
        _store.AppendActivity(new SyncActivityRecord
        {
            WorkspaceId = _ws,
            SessionId = "sync_1",
            CycleCount = 3,
            AlphaFiles = 100,
            BetaFiles = 98,
            AlphaBytes = 5000,
            BetaBytes = 4900,
            CurrentFile = "src/a.txt",
            Status = "watching",
        });

        var recent = _store.GetRecentActivity(_ws);

        recent.Should().ContainSingle();
        recent[0].SessionId.Should().Be("sync_1");
        recent[0].CycleCount.Should().Be(3UL);
        recent[0].AlphaFiles.Should().Be(100UL);
        recent[0].CurrentFile.Should().Be("src/a.txt");
    }

    [Fact]
    public void Activity_HandlesNullCurrentFile()
    {
        _store.AppendActivity(new SyncActivityRecord
        {
            WorkspaceId = _ws,
            SessionId = "s",
            Status = "watching",
        });

        _store.GetLastActivity(_ws)!.CurrentFile.Should().BeNull();
    }

    [Fact]
    public void Activity_OrdersByTimeDescending()
    {
        for (var i = 1; i <= 3; i++)
        {
            _store.AppendActivity(new SyncActivityRecord
            {
                WorkspaceId = _ws,
                SessionId = "s",
                CycleCount = (ulong)i,
                ObservedAt = DateTimeOffset.UtcNow.AddSeconds(i),
                Status = "watching",
            });
        }

        _store.GetLastActivity(_ws)!.CycleCount.Should().Be(3UL);
    }

    // ---------- 问题流 ----------

    [Fact]
    public void Problems_AppendAndCount()
    {
        _store.AppendProblems(_ws, "sync_1",
        [
            ("alpha", "scan", "locked.db", "permission denied"),
            ("beta", "transition", "ro.txt", "read-only file system"),
            ("beta", "scan", null, "generic failure"),
        ]);

        _store.CountUnresolvedProblems(_ws).Should().Be(3);
    }

    // ---------- 基线快照 ----------

    [Fact]
    public void Snapshot_CreateAndLoad()
    {
        var entries = new List<Entry>
        {
            F("a.txt", 100),
            F("src/b.txt", 200),
            new("emptydir", IsDir: true, Size: 0, MtimeMs: 0),
            new("link", false, 0, 0, IsSymlink: true, LinkTarget: "../target"),
        };

        var id = _store.CreateSnapshot(_ws, entries, purpose: "baseline");
        var loaded = _store.LoadSnapshotEntries(id);

        loaded.Should().HaveCount(4);
        loaded.Should().ContainSingle(e => e.IsDir && e.Path == "emptydir");
        loaded.Should().ContainSingle(e => e.IsSymlink && e.LinkTarget == "../target");

        var info = _store.GetLatestSnapshot(_ws, "baseline");
        info!.FileCount.Should().Be(3);         // 目录不计入 file_count
        info.TotalBytes.Should().Be(300);
        info.Purpose.Should().Be("baseline");
    }

    [Fact]
    public void Snapshot_PreservesHash()
    {
        byte[] hash = [1, 2, 3, 4];
        var id = _store.CreateSnapshot(_ws, [F("a.txt") with { Hash = hash }]);

        _store.LoadSnapshotEntries(id)[0].Hash.Should().BeEquivalentTo(hash);
    }

    [Fact]
    public void Snapshot_FiltersByPurpose()
    {
        _store.CreateSnapshot(_ws, [F("a.txt")], purpose: "sync");
        _store.CreateSnapshot(_ws, [F("b.txt")], purpose: "baseline");

        _store.GetLatestSnapshot(_ws, "sync")!.Purpose.Should().Be("sync");
        _store.GetLatestSnapshot(_ws, "baseline")!.Purpose.Should().Be("baseline");
        _store.ListSnapshots(_ws).Should().HaveCount(2);
    }

    [Fact]
    public void Snapshot_PruneKeepsMostRecent()
    {
        for (var i = 0; i < 5; i++)
        {
            _store.CreateSnapshot(_ws, [F($"f{i}.txt")]);
            Thread.Sleep(2);   // 保证 created_at 有序
        }

        _store.ListSnapshots(_ws).Should().HaveCount(5);
        _store.PruneSnapshots(_ws, keep: 2);
        _store.ListSnapshots(_ws).Should().HaveCount(2);
    }

    [Fact]
    public void Snapshot_EmptyWorkspaceReturnsNull() =>
        _store.GetLatestSnapshot(Guid.NewGuid()).Should().BeNull();

    [Fact]
    public void EndpointFingerprints_SaveLoadAndDropChangedMetadata()
    {
        var original = F("a.txt") with { Hash = [1, 2, 3] };

        _store.SaveEndpointFingerprints(
            _ws,
            Endpoint.Local,
            new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                [original.Path] = original,
            });

        _store.LoadEndpointFingerprints(_ws, Endpoint.Local)["a.txt"].Hash
            .Should().Equal([1, 2, 3]);

        // 元数据改变且这次没有新哈希时，旧内容身份不可继续复用。
        _store.SaveEndpointFingerprints(
            _ws,
            Endpoint.Local,
            new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                [original.Path] = original with
                {
                    MtimeMs = original.MtimeMs + 1,
                    Hash = null,
                },
            });

        _store.LoadEndpointFingerprints(_ws, Endpoint.Local).Should().BeEmpty();
    }

    [Fact]
    public void EndpointFingerprints_ClearRemovesBothEndpoints()
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt") with { Hash = [4, 5, 6] },
        };
        _store.SaveEndpointFingerprints(_ws, Endpoint.Local, entries);
        _store.SaveEndpointFingerprints(_ws, Endpoint.Remote, entries);

        _store.ClearEndpointFingerprints(_ws);

        _store.LoadEndpointFingerprints(_ws, Endpoint.Local).Should().BeEmpty();
        _store.LoadEndpointFingerprints(_ws, Endpoint.Remote).Should().BeEmpty();
    }

    [Fact]
    public void ContentHashFormatMigration_ClearsOldHashesOnlyOnce()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sstest-migration-{Guid.NewGuid():N}.db");
        var workspaceId = Guid.NewGuid();
        long snapshotId;

        try
        {
            using (var first = new StateStore(path))
            {
                snapshotId = first.CreateSnapshot(
                    workspaceId,
                    [F("a.txt") with { Hash = [1, 2, 3] }]);
                first.SaveEndpointFingerprints(
                    workspaceId,
                    Endpoint.Local,
                    new Dictionary<string, Entry>(StringComparer.Ordinal)
                    {
                        ["a.txt"] = F("a.txt") with { Hash = [1, 2, 3] },
                    });
            }

            // 模拟升级前的数据库版本，验证版本切换会清理旧哈希。
            using (var connection = new SqliteConnection($"Data Source={path}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "UPDATE state_metadata SET value = 'raw-bytes-v0' " +
                    "WHERE key = 'content_hash_format';";
                command.ExecuteNonQuery();
            }

            using (var second = new StateStore(path))
            {
                second.LoadSnapshotEntries(snapshotId)[0].Hash.Should().BeNull();
                second.LoadEndpointFingerprints(workspaceId, Endpoint.Local)
                    .Should().BeEmpty();

                second.SaveEndpointFingerprints(
                    workspaceId,
                    Endpoint.Local,
                    new Dictionary<string, Entry>(StringComparer.Ordinal)
                    {
                        ["a.txt"] = F("a.txt") with { Hash = [4, 5, 6] },
                    });
            }

            using (var third = new StateStore(path))
            {
                third.LoadEndpointFingerprints(workspaceId, Endpoint.Local)["a.txt"]
                    .Hash.Should().Equal([4, 5, 6]);
            }
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try
                {
                    File.Delete(path + suffix);
                }
                catch
                {
                    // 测试清理失败不影响断言结果。
                }
            }
        }
    }

    // ---------- 回收站 ----------

    [Fact]
    public void Trash_BatchNameIncludesSecondsAndSyncId()
    {
        var syncId = Guid.NewGuid();
        var batch = StateStore.NewTrashBatch(syncId);

        // 格式 yyyyMMdd-HHmmss-xxxxxxxx，避免同一分钟两次同步互相覆盖
        batch.Should().MatchRegex(@"^\d{8}-\d{6}-[0-9a-f]{8}$");
        batch.Should().EndWith(syncId.ToString("N")[..8]);
    }

    [Fact]
    public void Trash_TwoBatchesInSameMinuteDiffer()
    {
        var a = StateStore.NewTrashBatch(Guid.NewGuid());
        var b = StateStore.NewTrashBatch(Guid.NewGuid());

        a.Should().NotBe(b);   // syncId 后缀保证唯一
    }

    [Fact]
    public void Trash_RecordAndQuerySize()
    {
        var batch = StateStore.NewTrashBatch(Guid.NewGuid());

        _store.RecordTrash(_ws, batch, Endpoint.Local, "a.txt", ".serversync-trash/x/a.txt",
            isDir: false, size: 500, retentionDays: 14);
        _store.RecordTrash(_ws, batch, Endpoint.Remote, "b.txt", ".serversync-trash/x/b.txt",
            isDir: false, size: 300, retentionDays: 14);

        _store.GetTrashSize(_ws).Should().Be(800);
    }

    [Fact]
    public void Trash_ExpiredItemsAreListed()
    {
        var batch = StateStore.NewTrashBatch(Guid.NewGuid());
        _store.RecordTrash(_ws, batch, Endpoint.Local, "old.txt", "t/old.txt",
            false, 100, retentionDays: 14);

        _store.ListExpiredTrash().Should().BeEmpty();

        // 15 天后应过期
        var expired = _store.ListExpiredTrash(DateTimeOffset.UtcNow.AddDays(15));
        expired.Should().ContainSingle().Which.OriginalPath.Should().Be("old.txt");
    }

    [Fact]
    public void Trash_DeleteRecords()
    {
        var batch = StateStore.NewTrashBatch(Guid.NewGuid());
        _store.RecordTrash(_ws, batch, Endpoint.Local, "a", "t/a", false, 10, 0);

        var items = _store.ListExpiredTrash(DateTimeOffset.UtcNow.AddSeconds(5));
        items.Should().ContainSingle();

        _store.DeleteTrashRecords(items.Select(i => i.Id));
        _store.GetTrashSize(_ws).Should().Be(0);
    }

    // ---------- 失败清单 ----------

    [Fact]
    public void Failures_RecordAndCount()
    {
        var syncId = Guid.NewGuid();

        _store.RecordFailure(_ws, syncId, "locked.exe", ChangeKind.Modify,
            "FileLocked", "被 node.exe 占用");
        _store.RecordFailure(_ws, syncId, "ro.txt", ChangeKind.Delete,
            "PermissionDenied", null);

        _store.CountFailures(syncId).Should().Be(2);
        _store.CountFailures(Guid.NewGuid()).Should().Be(0);
    }

    // ---------- 历史 ----------

    [Fact]
    public void History_AppendAndRead()
    {
        _store.AppendHistory(_ws, "Push", "OK", "12 个文件");
        _store.AppendHistory(null, "AppStart", "OK");

        var history = _store.GetHistory();

        history.Should().HaveCount(2);
        history.Should().ContainSingle(h => h.WorkspaceId == _ws && h.Action == "Push");
        history.Should().ContainSingle(h => h.WorkspaceId == null && h.Action == "AppStart");
    }

    [Fact]
    public void Store_CreatesDirectoryIfMissing()
    {
        var nested = Path.Combine(
            Path.GetTempPath(), $"sstest-{Guid.NewGuid():N}", "sub", "state.db");

        using var s = new StateStore(nested);
        s.AppendHistory(null, "Probe", "OK");
        s.GetHistory().Should().ContainSingle();

        s.Dispose();
        Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(nested)!)!, true);
    }
}

public class SafetyBridgeTests
{
    [Theory]
    [InlineData("halted-on-root-deletion", "alpha root deletion detected", HaltCause.RootDeletion)]
    [InlineData("halted", "beta root emptying detected", HaltCause.RootEmptying)]
    [InlineData("halted", "root type change on alpha", HaltCause.RootTypeChange)]
    [InlineData("connecting-alpha", "unable to connect: dial tcp timeout", HaltCause.ConnectionLost)]
    [InlineData("halted", "something totally unexpected", HaltCause.Unknown)]
    public void Diagnose_ClassifiesHaltCause(string status, string error, HaltCause expected) =>
        SafetyBridge.Diagnose(status, error).Cause.Should().Be(expected);

    [Fact]
    public void Diagnose_RootDeletionOffersUndoFirst()
    {
        var d = SafetyBridge.Diagnose("halted", "root deletion detected");

        d.Options.Should().StartWith([HaltResolution.UndoDeletion]);
        d.Title.Should().Contain("删除");
    }

    [Fact]
    public void Diagnose_AlwaysIncludesBestEffortCaveat()
    {
        // 不能对用户承诺"一定拦得住"——目录删除非原子
        var d = SafetyBridge.Diagnose("halted", "root deletion");

        d.Caveat.Should().Contain("尽力而为");
        d.Caveat.Should().Contain("快照回滚");
    }

    [Fact]
    public void Diagnose_HandlesNullError()
    {
        var d = SafetyBridge.Diagnose("paused", null);

        d.Cause.Should().Be(HaltCause.Unknown);
        d.Explanation.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void DescribeResolution_IsHumanReadable()
    {
        SafetyBridge.DescribeResolution(HaltResolution.ConfirmDeletion)
            .Should().Contain("确认继续");
        SafetyBridge.DescribeResolution(HaltResolution.UndoDeletion)
            .Should().Contain("撤销");
        SafetyBridge.DescribeResolution(HaltResolution.RecreateSession)
            .Should().Contain("重建");
    }
}

public class SshEnvironmentTests
{
    [Fact]
    public void UnencryptedKey_MakesAgentOptional()
    {
        var env = new ServerSync.Core.Platform.SshEnvironment(
            SshPath: @"C:\Windows\System32\OpenSSH\ssh.exe",
            ConfigExists: true,
            ConfigPath: "cfg",
            Hosts: ["example-host"],
            AgentRunning: false,
            HasUnencryptedKey: true);

        env.NeedsAgent.Should().BeFalse();
        env.IsReady.Should().BeTrue();          // agent 未运行也算就绪
        env.AgentAdvice.Should().Contain("可直接使用");
    }

    [Fact]
    public void EncryptedKeyWithoutAgent_IsNotReady()
    {
        var env = new ServerSync.Core.Platform.SshEnvironment(
            SshPath: @"C:\ssh.exe",
            ConfigExists: true,
            ConfigPath: "cfg",
            Hosts: [],
            AgentRunning: false,
            HasUnencryptedKey: false);

        env.NeedsAgent.Should().BeTrue();
        env.IsReady.Should().BeFalse();
        env.AgentAdvice.Should().Contain("请启动");
    }

    [Fact]
    public void MissingSsh_IsNeverReady()
    {
        var env = new ServerSync.Core.Platform.SshEnvironment(
            null, false, "cfg", [], AgentRunning: true, HasUnencryptedKey: true);

        env.IsReady.Should().BeFalse();
    }
}
