using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public class DiffScannerTests
{
    private const long T0 = 1_788_000_000_000;   // 基准时刻

    private static Entry F(string path, long size = 100, long mtime = T0) =>
        new(path, IsDir: false, Size: size, MtimeMs: mtime);

    private static Entry D(string path) =>
        new(path, IsDir: true, Size: 0, MtimeMs: T0);

    private static Dictionary<string, Entry> Map(params Entry[] entries) =>
        entries.ToDictionary(e => e.Path, e => e, StringComparer.Ordinal);

    private static readonly DiffScanner Scanner = new();

    // ================= 三方比较：8 种存在性组合 =================

    [Fact]
    public void Merge_LocalOnlyAdd_PushesToRemote()
    {
        var plan = Scanner.PlanMerge(Map(), Map(F("a.txt")), Map());

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Add);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.LocalToRemote);
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_RemoteOnlyAdd_PullsToLocal()
    {
        var plan = Scanner.PlanMerge(Map(), Map(), Map(F("a.txt")));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Flow.Should().Be(ChangeFlow.RemoteToLocal);
    }

    [Fact]
    public void Merge_BothAddedSameContent_IsSkipped()
    {
        var plan = Scanner.PlanMerge(Map(), Map(F("a.txt")), Map(F("a.txt")));

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_BothAddedSameContent_DifferentMtimeIsSkippedWhenHashesMatch()
    {
        var local = F("a.txt", 100, T0) with { Hash = [1, 2, 3] };
        var remote = F("a.txt", 100, T0 + 60_000) with { Hash = [1, 2, 3] };

        var plan = Scanner.PlanMerge(Map(), Map(local), Map(remote));

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_BothAddedDifferent_IsConflict()
    {
        var plan = Scanner.PlanMerge(
            Map(), Map(F("a.txt", 100)), Map(F("a.txt", 200)));

        plan.Conflicts.Should().ContainSingle();
        plan.Conflicts[0].Kind.Should().Be(ConflictKind.BothAdded);
        plan.CanExecute.Should().BeFalse();   // 未裁决冲突阻止执行
    }

    [Fact]
    public void Merge_DifferentVersionedFilenamesAreIndependentPaths()
    {
        var oldVersion = F("deck/示例演示_v23.pptx", 100, T0);
        var newVersion = F("deck/示例演示_v24.pptx", 200, T0 + 1000);

        var plan = Scanner.PlanMerge(
            Map(oldVersion),
            Map(oldVersion, newVersion),
            Map(oldVersion));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Add);
        plan.Changes[0].Path.Should().Be(newVersion.Path);
        plan.Changes.Should().NotContain(change => change.Kind == ChangeKind.Delete);
    }

    [Fact]
    public void Merge_BothDeleted_IsSkipped()
    {
        var plan = Scanner.PlanMerge(Map(F("a.txt")), Map(), Map());

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_RemoteDeletedLocalUntouched_DeletesLocal()
    {
        var baseline = Map(F("a.txt"));
        var plan = Scanner.PlanMerge(baseline, Map(F("a.txt")), Map());

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Delete);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.RemoteToLocal);
    }

    [Fact]
    public void Merge_LocalDeletedRemoteUntouched_DeletesRemote()
    {
        var baseline = Map(F("a.txt"));
        var plan = Scanner.PlanMerge(baseline, Map(), Map(F("a.txt")));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Delete);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.LocalToRemote);
    }

    [Fact]
    public void Merge_RemoteDeletedLocalModified_IsConflict()
    {
        var baseline = Map(F("a.txt", 100));
        var plan = Scanner.PlanMerge(baseline, Map(F("a.txt", 999)), Map());

        plan.Conflicts.Should().ContainSingle();
        plan.Conflicts[0].Kind.Should().Be(ConflictKind.DeletedVsModified);
        plan.Conflicts[0].Local.Should().NotBeNull();
        plan.Conflicts[0].Remote.Should().BeNull();
    }

    [Fact]
    public void Merge_LocalDeletedRemoteModified_IsConflict()
    {
        var baseline = Map(F("a.txt", 100));
        var plan = Scanner.PlanMerge(baseline, Map(), Map(F("a.txt", 999)));

        plan.Conflicts.Should().ContainSingle();
        plan.Conflicts[0].Kind.Should().Be(ConflictKind.DeletedVsModified);
        plan.Conflicts[0].Local.Should().BeNull();
        plan.Conflicts[0].Remote.Should().NotBeNull();
    }

    // ================= 修改场景 =================

    [Fact]
    public void Merge_NothingChanged_IsSkipped()
    {
        var e = F("a.txt");
        var plan = Scanner.PlanMerge(Map(e), Map(e), Map(e));

        plan.Changes.Should().BeEmpty();
    }

    [Fact]
    public void Merge_OnlyLocalModified_Pushes()
    {
        var baseline = Map(F("a.txt", 100));
        var plan = Scanner.PlanMerge(
            baseline, Map(F("a.txt", 150)), Map(F("a.txt", 100)));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Modify);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.LocalToRemote);
        plan.Changes[0].RequiresTargetReset.Should().BeFalse();
    }

    [Fact]
    public void Merge_OnlyRemoteModified_Pulls()
    {
        var baseline = Map(F("a.txt", 100));
        var plan = Scanner.PlanMerge(
            baseline, Map(F("a.txt", 100)), Map(F("a.txt", 150)));

        plan.Changes[0].Flow.Should().Be(ChangeFlow.RemoteToLocal);
        plan.Changes[0].RequiresTargetReset.Should().BeFalse();
    }

    [Fact]
    public void Merge_BothModifiedIdentically_IsSkipped()
    {
        var baseline = Map(F("a.txt", 100));
        var same = F("a.txt", 200, T0 + 5000);
        var plan = Scanner.PlanMerge(baseline, Map(same), Map(same));

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_BothModifiedSameContent_DifferentMtimeIsSkippedWhenHashesMatch()
    {
        var baseline = F("a.txt", 100, T0) with { Hash = [0] };
        var local = F("a.txt", 200, T0 + 5_000) with { Hash = [1, 2, 3] };
        var remote = F("a.txt", 200, T0 + 60_000) with { Hash = [1, 2, 3] };

        var plan = Scanner.PlanMerge(Map(baseline), Map(local), Map(remote));

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_SameContentWithOnlyOneEndpointMtimeChangedIsSkipped()
    {
        var baseline = F("a.txt", 100, T0);
        var local = F("a.txt", 100, T0) with { Hash = [1, 2, 3] };
        var remote = F("a.txt", 100, T0 + 60_000) with { Hash = [1, 2, 3] };

        var plan = Scanner.PlanMerge(Map(baseline), Map(local), Map(remote));

        plan.Changes.Should().BeEmpty();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_BothModifiedDifferently_IsConflict()
    {
        var baseline = Map(F("a.txt", 100));
        var plan = Scanner.PlanMerge(
            baseline, Map(F("a.txt", 200)), Map(F("a.txt", 300)));

        plan.Conflicts.Should().ContainSingle();
        plan.Conflicts[0].Kind.Should().Be(ConflictKind.BothModified);
    }

    [Fact]
    public void Merge_BothModified_LocalNewestWinsAgainstBaseline()
    {
        var baseline = Map(F("a.txt", 100, T0));
        var local = F("a.txt", 200, T0 + 5_000);
        var remote = F("a.txt", 300, T0 + 2_000);

        var plan = Scanner.PlanMerge(baseline, Map(local), Map(remote));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Modify);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.LocalToRemote);
        plan.Changes[0].RequiresTargetReset.Should().BeTrue();
        plan.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Merge_BothModified_RemoteNewestWinsAgainstBaseline()
    {
        var baseline = Map(F("a.txt", 100, T0));
        var local = F("a.txt", 200, T0 + 2_000);
        var remote = F("a.txt", 300, T0 + 5_000);

        var plan = Scanner.PlanMerge(baseline, Map(local), Map(remote));

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Modify);
        plan.Changes[0].Flow.Should().Be(ChangeFlow.RemoteToLocal);
        plan.Changes[0].RequiresTargetReset.Should().BeTrue();
        plan.Conflicts.Should().BeEmpty();
    }

    // ================= 相等判定：基线精确 vs 跨端容差 =================

    [Fact]
    public void EqualToBaseline_RequiresExactMtime()
    {
        // 与基线比【不允许】容差 —— 1 秒内改回同大小的文件必须被检出
        var baseline = F("a.txt", 100, T0);
        var current = F("a.txt", 100, T0 + 500);   // 差 0.5 秒

        Scanner.EqualToBaseline(current, baseline).Should().BeFalse();
    }

    [Fact]
    public void EqualToBaseline_UsesMatchingHashBeforeMtime()
    {
        var baseline = F("a.txt", 100, T0) with { Hash = [7, 8] };
        var current = F("a.txt", 100, T0 + 60_000) with { Hash = [7, 8] };

        Scanner.EqualToBaseline(current, baseline).Should().BeTrue();
    }

    [Fact]
    public void EqualToBaseline_AllowsTextSizeDifferenceWhenCanonicalHashMatches()
    {
        var baseline = F("a.txt", 100, T0) with { Hash = [7, 8] };
        var current = F("a.txt", 101, T0 + 60_000) with { Hash = [7, 8] };

        Scanner.EqualToBaseline(current, baseline).Should().BeTrue();
    }

    [Fact]
    public void EqualAcrossEnds_AllowsToleranceWithinModifyWindow()
    {
        // 跨端比【允许】容差 —— 不同文件系统精度不同
        var a = F("a.txt", 100, T0);
        var b = F("a.txt", 100, T0 + 900);   // 差 0.9 秒，在 1 秒窗口内

        Scanner.EqualAcrossEnds(a, b).Should().BeTrue();
    }

    [Fact]
    public void EqualAcrossEnds_RejectsBeyondModifyWindow()
    {
        var a = F("a.txt", 100, T0);
        var b = F("a.txt", 100, T0 + 1500);   // 超出 1 秒窗口

        Scanner.EqualAcrossEnds(a, b).Should().BeFalse();
    }

    [Fact]
    public void EqualAcrossEnds_SizeDifferenceAlwaysWins()
    {
        Scanner.EqualAcrossEnds(F("a.txt", 100), F("a.txt", 101)).Should().BeFalse();
    }

    [Fact]
    public void EqualAcrossEnds_AllowsCanonicalTextHashAcrossLineEndingSizeDifference()
    {
        var local = F("a.txt", 100) with { Hash = [7, 8] };
        var remote = F("a.txt", 101) with { Hash = [7, 8] };

        Scanner.EqualAcrossEnds(local, remote).Should().BeTrue();
    }

    [Fact]
    public void ModifyWindow_DoesNotLeakIntoBaselineComparison()
    {
        // 回归测试：曾用同一个带容差的 Same() 同时比基线和跨端，
        // 会导致「1 秒内改回同大小」的修改被漏检
        var baseline = F("cfg.txt", 100, T0);
        var localTouchedWithin1s = F("cfg.txt", 100, T0 + 800);

        Scanner.EqualAcrossEnds(localTouchedWithin1s, baseline).Should().BeTrue();
        Scanner.EqualToBaseline(localTouchedWithin1s, baseline).Should().BeFalse();
    }

    // ================= 关键小文件强制 hash =================

    [Theory]
    [InlineData("config/app.json", true)]
    [InlineData("docker-compose.yaml", true)]
    [InlineData(".env", true)]            // `*` 可匹配空串，且 .env 本就该走 hash
    [InlineData("app.env", true)]
    [InlineData(".env.local", true)]
    [InlineData("package-lock.lock", true)]
    [InlineData("src/index.tsx", false)]
    [InlineData("README.md", false)]
    public void MustHash_TargetsSmallCriticalFiles(string path, bool expected) =>
        DiffScanner.MustHash(F(path, 1024)).Should().Be(expected);

    [Fact]
    public void MustHash_SkipsLargeFiles() =>
        DiffScanner.MustHash(F("big.json", 5 * 1024 * 1024)).Should().BeFalse();

    [Fact]
    public void MustHash_SkipsDirectories() =>
        DiffScanner.MustHash(D("config.json")).Should().BeFalse();

    // ================= 目录处理 =================

    [Fact]
    public void Merge_EmptyDirectoryIsTracked()
    {
        // 空目录必须同步 —— 原版 rsync -a 会自动处理，自研引擎若只枚举文件会功能退化
        var plan = Scanner.PlanMerge(Map(), Map(D("logs")), Map());

        plan.Changes.Should().ContainSingle();
        plan.Changes[0].IsDir.Should().BeTrue();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Add);
    }

    [Fact]
    public void Merge_DirectoryComparesOnlyExistence()
    {
        // 目录的 mtime 常因内容变动而改变，不应触发"修改"
        var baseline = Map(new Entry("d", true, 0, T0));
        var local = Map(new Entry("d", true, 0, T0 + 999999));
        var remote = Map(new Entry("d", true, 0, T0));

        var plan = Scanner.PlanMerge(baseline, local, remote);
        plan.Changes.Should().BeEmpty();
    }

    [Fact]
    public void Merge_FileToDirectoryChange_IsDetectedAsDifferent()
    {
        var baseline = Map(F("x"));
        var local = Map(D("x"));       // 变成目录
        var remote = Map(F("x"));

        var plan = Scanner.PlanMerge(baseline, local, remote);
        plan.Changes.Should().ContainSingle();
        plan.Changes[0].Kind.Should().Be(ChangeKind.Modify);
    }

    // ================= 镜像模式 =================

    [Fact]
    public void Mirror_AddsModifiesAndDeletes()
    {
        var source = Map(F("keep.txt", 100), F("new.txt", 50), F("changed.txt", 300));
        var target = Map(F("keep.txt", 100), F("changed.txt", 200), F("stale.txt", 10));

        var plan = Scanner.PlanMirror(source, target, ChangeFlow.LocalToRemote);

        plan.AddCount.Should().Be(1);
        plan.ModifyCount.Should().Be(1);
        plan.DeleteCount.Should().Be(1);
        plan.Changes.Single(c => c.Kind == ChangeKind.Delete).Path.Should().Be("stale.txt");
        plan.Role.Should().Be(SyncRole.Push);
    }

    [Fact]
    public void Mirror_NeverProducesConflicts()
    {
        var plan = Scanner.PlanMirror(
            Map(F("a.txt", 1)), Map(F("a.txt", 2)), ChangeFlow.RemoteToLocal);

        plan.Conflicts.Should().BeEmpty();
        plan.CanExecute.Should().BeTrue();
        plan.Role.Should().Be(SyncRole.Pull);
    }

    // ================= 统计 =================

    [Fact]
    public void Plan_CountsAndBytes()
    {
        var plan = Scanner.PlanMerge(
            Map(),
            Map(F("a.txt", 100), F("b.txt", 250)),
            Map());

        plan.AddCount.Should().Be(2);
        plan.TotalBytes.Should().Be(350);
    }
}

public class ExecutionOrderTests
{
    private static FileChange C(ChangeKind kind, string path, bool isDir = false) =>
        new(kind, ChangeFlow.LocalToRemote, path, isDir);

    [Fact]
    public void Sort_FollowsFourPhases()
    {
        var input = new List<FileChange>
        {
            C(ChangeKind.Delete, "old/deep", isDir: true),
            C(ChangeKind.Delete, "old", isDir: true),
            C(ChangeKind.Delete, "old/deep/f.txt"),
            C(ChangeKind.Add, "new/sub", isDir: true),
            C(ChangeKind.Add, "new", isDir: true),
            C(ChangeKind.Add, "new/sub/f.txt"),
        };

        var sorted = ExecutionOrder.Sort(input);
        var kinds = sorted.Select(c => (c.Kind, c.IsDir, c.Path)).ToList();

        // 阶段 1：建目录（父先子后）
        kinds[0].Should().Be((ChangeKind.Add, true, "new"));
        kinds[1].Should().Be((ChangeKind.Add, true, "new/sub"));

        // 阶段 2：传文件
        kinds[2].Should().Be((ChangeKind.Add, false, "new/sub/f.txt"));

        // 阶段 3：删文件
        kinds[3].Should().Be((ChangeKind.Delete, false, "old/deep/f.txt"));

        // 阶段 4：删目录（子先父后）
        kinds[4].Should().Be((ChangeKind.Delete, true, "old/deep"));
        kinds[5].Should().Be((ChangeKind.Delete, true, "old"));
    }

    [Fact]
    public void Sort_ExcludesUncheckedItems()
    {
        var excluded = C(ChangeKind.Add, "skip.txt");
        excluded.IsExcluded = true;

        var sorted = ExecutionOrder.Sort([excluded, C(ChangeKind.Add, "keep.txt")]);

        sorted.Should().ContainSingle().Which.Path.Should().Be("keep.txt");
    }

    [Fact]
    public void FindTypeSwaps_DetectsFileDirectoryExchange()
    {
        var source = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["config"] = new("config", true, 0, 0),        // 源端是目录
            ["same.txt"] = new("same.txt", false, 10, 0),
        };
        var target = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["config"] = new("config", false, 500, 0),     // 目标端是文件
            ["same.txt"] = new("same.txt", false, 10, 0),
        };

        ExecutionOrder.FindTypeSwaps(source, target)
            .Should().ContainSingle().Which.Should().Be("config");
    }

    [Fact]
    public void FindCaseOnlyRenames_DetectsCaseChange()
    {
        var source = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["foo.txt"] = new("foo.txt", false, 10, 0),
        };
        var target = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["Foo.txt"] = new("Foo.txt", false, 10, 0),
        };

        var renames = ExecutionOrder.FindCaseOnlyRenames(source, target);

        renames.Should().ContainSingle();
        renames[0].Should().Be(("Foo.txt", "foo.txt"));
    }

    [Fact]
    public void FindCaseOnlyRenames_IgnoresExactMatches()
    {
        var map = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = new("a.txt", false, 10, 0),
        };

        ExecutionOrder.FindCaseOnlyRenames(map, map).Should().BeEmpty();
    }
}
