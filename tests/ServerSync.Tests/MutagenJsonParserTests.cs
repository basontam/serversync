using FluentAssertions;
using ServerSync.Core.Mutagen;
using Xunit;

namespace ServerSync.Tests;

/// <summary>
/// Mutagen JSON 契约测试（规格 §10.1b）。
/// 这些样本按 pkg/api/models 的结构手工构造，用于验证 DTO 能正确处理：
///   1. Go 嵌入指针字段被【提升到父层级】（不是嵌套对象）
///   2. omitempty 导致的【键缺失】（不是 null，是整个键不存在）
/// P0 阶段需用真实 mutagen 输出替换这些样本并复核。
/// </summary>
public class MutagenJsonParserTests
{
    [Fact]
    public void Parse_EmptyOutput_ReturnsEmptyList()
    {
        MutagenBridge.ParseSessions("").Should().BeEmpty();
        MutagenBridge.ParseSessions("  ").Should().BeEmpty();
        MutagenBridge.ParseSessions("null").Should().BeEmpty();
        MutagenBridge.ParseSessions("[]").Should().BeEmpty();
    }

    [Fact]
    public void Parse_UnpausedSession_LiftsSessionStateFieldsToTopLevel()
    {
        // 陷阱一：SessionState 是嵌入指针，未暂停时其字段直接出现在顶层
        const string json = """
        [{
          "identifier": "sync_abc123",
          "version": 1,
          "creationTime": "2026-08-31T14:30:00.123456789Z",
          "creatingVersion": "0.18.1",
          "name": "serversync-1a2b3c4d",
          "labels": { "serversync-workspace": "00000000-0000-4000-8000-000000000001" },
          "paused": false,
          "status": "watching",
          "successfulCycles": 42,
          "alpha": { "protocol": "local", "path": "D:\\code\\proj", "connected": true,
                     "scanned": true, "files": 1200, "directories": 80, "totalFileSize": 5242880 },
          "beta":  { "protocol": "ssh", "host": "example-host", "path": "/opt/ws/proj", "connected": true,
                     "scanned": true, "files": 1198, "directories": 80, "totalFileSize": 5240000 }
        }]
        """;

        var sessions = MutagenBridge.ParseSessions(json);

        sessions.Should().HaveCount(1);
        var s = sessions[0];

        s.Identifier.Should().Be("sync_abc123");
        s.Name.Should().Be("serversync-1a2b3c4d");
        s.Paused.Should().BeFalse();
        s.Status.Should().Be("watching");
        s.SuccessfulCycles.Should().Be(42UL);          // ← 提升到顶层的字段
        s.LastError.Should().BeNull();                  // omitempty，键不存在
        s.Conflicts.Should().BeNull();                   // omitempty，键不存在（不是空数组）
        s.HasConflicts.Should().BeFalse();
        s.IsHalted.Should().BeFalse();

        s.GetWorkspaceId().Should().Be(Guid.Parse("00000000-0000-4000-8000-000000000001"));

        // 陷阱一同样作用于 Endpoint
        s.Alpha.Connected.Should().BeTrue();
        s.Alpha.Files.Should().Be(1200UL);              // ← EndpointState 提升
        s.Alpha.TotalFileSize.Should().Be(5242880UL);
        s.Beta.Host.Should().Be("example-host");
        s.Beta.Files.Should().Be(1198UL);
    }

    [Fact]
    public void Parse_PausedSession_OmitsSessionStateFields()
    {
        // 暂停时 SessionState 为 nil，相关字段全部不出现
        const string json = """
        [{
          "identifier": "sync_paused",
          "version": 1,
          "creationTime": "2026-08-31T14:30:00Z",
          "creatingVersion": "0.18.1",
          "paused": true,
          "status": "paused",
          "alpha": { "protocol": "local", "path": "D:\\code", "connected": false },
          "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": false }
        }]
        """;

        var s = MutagenBridge.ParseSessions(json)[0];

        s.Paused.Should().BeTrue();
        s.SuccessfulCycles.Should().Be(0UL);      // 键不存在 → 默认值
        s.LastError.Should().BeNull();
        s.Conflicts.Should().BeNull();
        s.IsHalted.Should().BeFalse();            // 暂停不算 halt

        // 未连接端点：EndpointState 字段全缺失
        s.Alpha.Connected.Should().BeFalse();
        s.Alpha.Scanned.Should().BeFalse();
        s.Alpha.Files.Should().Be(0UL);
        s.Alpha.HasProblems.Should().BeFalse();
    }

    [Fact]
    public void Parse_HaltedSession_IsDetected()
    {
        // 安全机制触发：未暂停但有 lastError
        const string json = """
        [{
          "identifier": "sync_halt",
          "version": 1,
          "creationTime": "2026-08-31T14:30:00Z",
          "creatingVersion": "0.18.1",
          "paused": false,
          "status": "halted-on-root-deletion",
          "lastError": "alpha root deletion detected",
          "alpha": { "protocol": "local", "path": "D:\\code", "connected": true },
          "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": true }
        }]
        """;

        var s = MutagenBridge.ParseSessions(json)[0];

        s.IsHalted.Should().BeTrue();
        s.LastError.Should().Be("alpha root deletion detected");
    }

    [Fact]
    public void Parse_ConflictsAndProblems()
    {
        const string json = """
        [{
          "identifier": "sync_conf",
          "version": 1,
          "creationTime": "2026-08-31T14:30:00Z",
          "creatingVersion": "0.18.1",
          "paused": false,
          "status": "watching",
          "conflicts": [{
            "root": "config/app.yaml",
            "alphaChanges": [{ "path": "config/app.yaml",
                               "new": { "kind": "file", "digest": "aabb", "size": 512 } }],
            "betaChanges":  [{ "path": "config/app.yaml",
                               "new": { "kind": "file", "digest": "ccdd", "size": 600 } }]
          }],
          "excludedConflicts": 3,
          "alpha": { "protocol": "local", "path": "D:\\code", "connected": true,
                     "scanned": true, "files": 10,
                     "scanProblems": [{ "path": "locked.db", "error": "permission denied" }] },
          "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": true,
                     "scanned": true, "files": 10,
                     "transitionProblems": [{ "path": "ro.txt", "error": "read-only file system" }] }
        }]
        """;

        var s = MutagenBridge.ParseSessions(json)[0];

        s.HasConflicts.Should().BeTrue();
        s.CanReuseForReadOnlyScan.Should().BeFalse();
        s.Conflicts.Should().HaveCount(1);
        s.ConflictCount.Should().Be(4);            // 1 已报告 + 3 被截断
        s.Conflicts![0].Root.Should().Be("config/app.yaml");
        s.Conflicts[0].AlphaChanges!.Should().HaveCount(1);
        s.Conflicts[0].AlphaChanges![0].New!.Digest.Should().Be("aabb");
        s.Conflicts[0].BetaChanges![0].New!.Size.Should().Be(600UL);

        s.Alpha.HasProblems.Should().BeTrue();
        s.Alpha.ScanProblems!.Should().ContainSingle()
            .Which.Error.Should().Be("permission denied");
        s.Beta.TransitionProblems!.Should().ContainSingle()
            .Which.Path.Should().Be("ro.txt");
    }

    [Fact]
    public void Parse_StagingProgress()
    {
        const string json = """
        [{
          "identifier": "sync_stage",
          "version": 1,
          "creationTime": "2026-08-31T14:30:00Z",
          "creatingVersion": "0.18.1",
          "paused": false,
          "status": "staging-beta",
          "alpha": { "protocol": "local", "path": "D:\\code", "connected": true },
          "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": true,
                     "stagingProgress": { "path": "src/big.bin",
                                          "receivedSize": 1048576, "expectedSize": 4194304,
                                          "receivedFiles": 30, "expectedFiles": 120,
                                          "totalReceivedSize": 9999 } }
        }]
        """;

        var s = MutagenBridge.ParseSessions(json)[0];
        var p = s.Beta.StagingProgress;

        p.Should().NotBeNull();
        p!.Path.Should().Be("src/big.bin");
        p.ReceivedFiles.Should().Be(30UL);
        p.ExpectedFiles.Should().Be(120UL);
        p.Fraction.Should().BeApproximately(0.25, 0.001);

        s.Alpha.StagingProgress.Should().BeNull();   // 非传输端无此字段
    }

    [Fact]
    public void Parse_SingleObjectInsteadOfArray()
    {
        // 用 {{ json (index . 0) }} 模板时会得到单个对象
        const string json = """
        { "identifier": "sync_one", "version": 1, "creationTime": "2026-08-31T14:30:00Z",
          "creatingVersion": "0.18.1", "paused": false, "status": "watching",
          "alpha": { "protocol": "local", "path": "D:\\code", "connected": true },
          "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": true } }
        """;

        MutagenBridge.ParseSessions(json).Should().ContainSingle()
            .Which.Identifier.Should().Be("sync_one");
    }

    [Fact]
    public void Parse_MissingWorkspaceLabel_ReturnsNull()
    {
        const string json = """
        [{ "identifier": "x", "version": 1, "creationTime": "2026-08-31T14:30:00Z",
           "creatingVersion": "0.18.1", "paused": false, "status": "watching",
           "alpha": { "protocol": "local", "path": "D:\\code", "connected": true },
           "beta":  { "protocol": "ssh", "path": "/opt/ws", "connected": true } }]
        """;

        MutagenBridge.ParseSessions(json)[0].GetWorkspaceId().Should().BeNull();
    }

    // ================================================================
    // 以下为【真实输出】样本，取自 mutagen v0.18.1 实测（2026-08-31）：
    //   mutagen sync list --label-selector serversync-workspace --template='{{ json . }}'
    // 这是契约测试的核心 —— 升级 Mutagen 后若此测试失败，说明格式变了。
    // ================================================================

    /// <summary>实测样本：稳定同步态（status=watching）。</summary>
    private const string RealSampleWatching = """
    [{"identifier":"sync_synthetic_fixture_001","version":1,
      "creationTime":"2000-01-01T00:00:00Z","creatingVersion":"0.18.1",
      "alpha":{"protocol":"local","path":"C:\\Users\\example-user\\AppData\\Local\\Temp\\sstest\\alpha",
               "ignore":{},"symlink":{},"watch":{},"permissions":{},"compression":{},
               "connected":true,"scanned":true,"directories":2,"files":2,"totalFileSize":7},
      "beta":{"protocol":"local","path":"C:\\Users\\example-user\\AppData\\Local\\Temp\\sstest\\beta",
              "ignore":{},"symlink":{},"watch":{},"permissions":{},"compression":{},
              "connected":true,"scanned":true,"directories":2,"files":2,"totalFileSize":7},
      "mode":"two-way-safe","ignore":{"paths":["node_modules"]},"symlink":{},
      "watch":{"mode":"portable"},"permissions":{},"compression":{},
      "name":"serversync-contract01",
      "labels":{"serversync-workspace":"00000000-0000-4000-8000-000000000001"},
      "paused":false,"status":"watching","successfulCycles":3}]
    """;

    /// <summary>实测样本：同步进行中（status=transitioning，beta 统计字段尚缺失）。</summary>
    private const string RealSampleTransitioning = """
    [{"identifier":"sync_synthetic_fixture_001","version":1,
      "creationTime":"2000-01-01T00:00:00Z","creatingVersion":"0.18.1",
      "alpha":{"protocol":"local","path":"C:\\Users\\example-user\\AppData\\Local\\Temp\\sstest\\alpha",
               "ignore":{},"symlink":{},"watch":{},"permissions":{},"compression":{},
               "connected":true,"scanned":true,"directories":2,"files":2,"totalFileSize":7},
      "beta":{"protocol":"local","path":"C:\\Users\\example-user\\AppData\\Local\\Temp\\sstest\\beta",
              "ignore":{},"symlink":{},"watch":{},"permissions":{},"compression":{},
              "connected":true,"scanned":true,"directories":1},
      "mode":"two-way-safe","ignore":{"paths":["node_modules"]},"symlink":{},
      "watch":{"mode":"portable"},"permissions":{},"compression":{},
      "name":"serversync-contract01",
      "labels":{"serversync-workspace":"00000000-0000-4000-8000-000000000001"},
      "paused":false,"status":"transitioning"}]
    """;

    [Fact]
    public void RealSample_Watching_ParsesCorrectly()
    {
        var s = MutagenBridge.ParseSessions(RealSampleWatching).Should().ContainSingle().Subject;

        s.Identifier.Should().StartWith("sync_");
        s.CreatingVersion.Should().Be("0.18.1");
        s.Name.Should().Be("serversync-contract01");
        s.Status.Should().Be(MutagenModes.Status.Watching);
        s.Paused.Should().BeFalse();
        s.IsHalted.Should().BeFalse();
        s.CanReuseForReadOnlyScan.Should().BeTrue();

        // 字段提升：successfulCycles 在顶层
        s.SuccessfulCycles.Should().Be(3UL);

        // Configuration 也被提升到 Session 层（实测发现，v1 DTO 曾漏建模）
        s.Mode.Should().Be(MutagenModes.TwoWaySafe);
        s.Watch!.Mode.Should().Be(MutagenModes.WatchPortable);
        s.Ignore!.Paths.Should().ContainSingle().Which.Should().Be("node_modules");

        // EndpointState 提升
        s.Alpha.Connected.Should().BeTrue();
        s.Alpha.Scanned.Should().BeTrue();
        s.Alpha.Files.Should().Be(2UL);
        s.Alpha.Directories.Should().Be(2UL);
        s.Alpha.TotalFileSize.Should().Be(7UL);
        s.Beta.Files.Should().Be(2UL);

        // 无冲突/无问题时键完全不存在
        s.Conflicts.Should().BeNull();
        s.Alpha.ScanProblems.Should().BeNull();
        s.Alpha.HasProblems.Should().BeFalse();
        s.Beta.StagingProgress.Should().BeNull();

        s.GetWorkspaceId().Should().Be(Guid.Parse("00000000-0000-4000-8000-000000000001"));
    }

    [Fact]
    public void RealSample_Transitioning_HandlesMissingBetaStats()
    {
        // 同步未完成时，beta 的 files / totalFileSize 键【整个不存在】
        // 这正是 omitempty 陷阱：不能假设键一定存在
        var s = MutagenBridge.ParseSessions(RealSampleTransitioning).Should().ContainSingle().Subject;

        s.Status.Should().Be(MutagenModes.Status.Transitioning);
        s.SuccessfulCycles.Should().Be(0UL);        // 键缺失 → 默认 0
        s.CanReuseForReadOnlyScan.Should().BeFalse();

        s.Beta.Connected.Should().BeTrue();
        s.Beta.Directories.Should().Be(1UL);
        s.Beta.Files.Should().Be(0UL);              // 键缺失 → 默认 0，不是异常
        s.Beta.TotalFileSize.Should().Be(0UL);
    }

    [Fact]
    public void RealSample_FileDropDetectionWorksOnRealFields()
    {
        // 验证 DeleteGuard 能直接消费实测字段
        var watching = MutagenBridge.ParseSessions(RealSampleWatching)[0];
        var transitioning = MutagenBridge.ParseSessions(RealSampleTransitioning)[0];

        watching.Beta.Files.Should().Be(2UL);
        transitioning.Beta.Files.Should().Be(0UL);

        // 从 2 → 0 是 100% 降幅，但基数太小不该触发计数阈值
        var verdict = ServerSync.Core.Safety.DeleteGuard.CheckFileDrop(
            watching.Beta.Files, transitioning.Beta.Files,
            new ServerSync.Core.Safety.DeleteGuardPolicy());

        verdict.DroppedCount.Should().Be(2UL);
        verdict.DroppedRatio.Should().Be(1.0);
        verdict.IsSuspicious.Should().BeTrue();     // 比例 100% 触发
    }

    [Fact]
    public void ExcludedConflictsAndProblemsAlsoBlockSnapshotReuse()
    {
        var session = new MutagenSession
        {
            Mode = MutagenModes.TwoWaySafe,
            Status = MutagenModes.Status.Watching,
            SuccessfulCycles = 1,
            ExcludedConflicts = 1,
            Alpha = new MutagenEndpoint
            {
                Connected = true,
                Scanned = true,
                Files = 1,
                TotalFileSize = 1,
                ExcludedScanProblems = 1,
            },
            Beta = new MutagenEndpoint
            {
                Connected = true,
                Scanned = true,
                Files = 1,
                TotalFileSize = 1,
            },
        };

        session.HasConflicts.Should().BeTrue();
        session.Alpha.HasProblems.Should().BeTrue();
        session.CanReuseForReadOnlyScan.Should().BeFalse();
    }
}
