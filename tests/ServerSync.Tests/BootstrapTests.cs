using FluentAssertions;
using ServerSync.Core.Bootstrap;
using ServerSync.Core.Models;
using Xunit;

namespace ServerSync.Tests;

public class ManifestTests : IDisposable
{
    private readonly string _dir;

    public ManifestTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"ssman-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // 清理失败不影响结论
        }
    }

    private static Entry F(string path, long size = 100, long mtime = 1_788_000_000_000) =>
        new(path, false, size, mtime, UnixMode: 420);

    private static Entry D(string path) =>
        new(path, true, 0, 1_788_000_000_000, UnixMode: 493);

    [Fact]
    public void From_BuildsHeaderAndSortsEntries()
    {
        var m = Manifest.From(
            [F("z.txt", 10), D("dir"), F("a.txt", 20)],
            "/opt/ws", "tar.gz", "tar", timestampsReliable: true);

        m.Header.Format.Should().Be("tar.gz");
        m.Header.Tool.Should().Be("tar");
        m.Header.SourceRoot.Should().Be("/opt/ws");
        m.Header.TimestampsReliable.Should().BeTrue();
        m.Header.EntryCount.Should().Be(3);
        m.Header.TotalBytes.Should().Be(30);        // 目录不计入

        // 路径已排序，保证清单可复现
        m.Entries.Select(e => e.Path).Should().ContainInOrder("a.txt", "dir", "z.txt");
    }

    [Fact]
    public async Task RoundTrip_PreservesAllFields()
    {
        var original = Manifest.From(
            [
                F("src/a.txt", 42, 1_788_123_456_789),
                D("emptydir"),
                new Entry("link", false, 0, 1_788_000_000_000,
                    IsSymlink: true, LinkTarget: "../target"),
                F("中文/文件.txt", 7),
            ],
            "/opt/ws", "zip", "7z", timestampsReliable: false);

        var path = Path.Combine(_dir, Manifest.FileName);
        await original.WriteToAsync(path);

        var loaded = await Manifest.ReadFromAsync(path);

        loaded.Header.Format.Should().Be("zip");
        loaded.Header.TimestampsReliable.Should().BeFalse();
        loaded.EntryCount.Should().Be(4);

        var file = loaded.Entries.Single(e => e.Path == "src/a.txt");
        file.Size.Should().Be(42);
        file.MtimeMs.Should().Be(1_788_123_456_789);
        file.Mode.Should().Be(420);
        file.IsDir.Should().BeFalse();

        loaded.Entries.Single(e => e.Path == "emptydir").IsDir.Should().BeTrue();

        var link = loaded.Entries.Single(e => e.Path == "link");
        link.IsSymlink.Should().BeTrue();
        link.LinkTarget.Should().Be("../target");

        loaded.Entries.Should().ContainSingle(e => e.Path == "中文/文件.txt");
    }

    [Fact]
    public async Task WriteToAsync_ProducesJsonLines()
    {
        var m = Manifest.From([F("a.txt"), F("b.txt")], "/x", "tar.gz", "tar", true);
        var path = Path.Combine(_dir, Manifest.FileName);
        await m.WriteToAsync(path);

        var lines = await File.ReadAllLinesAsync(path);

        lines.Should().HaveCount(3);                    // 1 header + 2 entries
        lines[0].Should().Contain("\"v\":1");
        lines[1].Should().StartWith("{").And.EndWith("}");
    }

    [Fact]
    public async Task ReadFromAsync_SkipsCorruptLines()
    {
        var path = Path.Combine(_dir, Manifest.FileName);
        await File.WriteAllLinesAsync(path,
        [
            """{"v":1,"format":"tar.gz","entryCount":2}""",
            """{"p":"good.txt","s":10,"m":1788000000000}""",
            "this is not json",
            """{"p":"also-good.txt","s":20,"m":1788000000000}""",
            "",
        ]);

        var m = await Manifest.ReadFromAsync(path);

        // 坏行跳过，不整体失败
        m.EntryCount.Should().Be(2);
        m.Entries.Select(e => e.Path).Should().Contain("good.txt").And.Contain("also-good.txt");
    }

    [Fact]
    public async Task ReadFromAsync_MissingFileThrows()
    {
        var act = () => Manifest.ReadFromAsync(Path.Combine(_dir, "nope.jsonl"));
        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public void PathIn_UsesConstantFileName() =>
        Manifest.PathIn(@"D:\code").Should().EndWith(".serversync-manifest.jsonl");
}

public class BootstrapServiceTests : IDisposable
{
    private readonly string _root;

    public BootstrapServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"ssboot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch
        {
            // 忽略
        }
    }

    // ---------- 首包判定 ----------

    [Fact]
    public void MoveContentsUp_MergesExistingNestedDirectories()
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(Path.Combine(source, "release", "nested"));
        Directory.CreateDirectory(Path.Combine(target, "release", "nested"));
        File.WriteAllText(Path.Combine(source, "release", "nested", "app.txt"), "新内容");
        File.WriteAllText(Path.Combine(target, "release", "nested", "app.txt"), "旧内容");

        BootstrapService.MoveContentsUp(source, target);

        File.ReadAllText(Path.Combine(target, "release", "nested", "app.txt")).Should().Be("新内容");
        Directory.Exists(source).Should().BeFalse();
    }

    [Fact]
    public void MoveContentsUp_OverwritesReadOnlyFileAndRemovesReadOnlySourceDirectory()
    {
        var source = Path.Combine(_root, "source");
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var destination = Path.Combine(target, "app.txt");
        File.WriteAllText(destination, "旧内容");
        File.SetAttributes(destination, File.GetAttributes(destination) | FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(source, "app.txt"), "新内容");
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);

        BootstrapService.MoveContentsUp(source, target);

        File.ReadAllText(destination).Should().Be("新内容");
        Directory.Exists(source).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, false, true)]   // 目录不存在 → 需要
    [InlineData(true, true, false, true)]     // 存在但为空 → 需要
    [InlineData(true, false, false, true)]    // 非空但无基线 → 需要（原版漏了这条）
    [InlineData(true, false, true, false)]    // 非空且有基线 → 走增量
    public void NeedsBootstrap_CoversThreeConditions(
        bool exists, bool empty, bool hasBaseline, bool expected) =>
        BootstrapService.NeedsBootstrap(exists, empty, hasBaseline).Should().Be(expected);

    [Fact]
    public void BuildTargetCleanupChangesPlansOnlyOrdinaryTargetExtras()
    {
        static Entry FileEntry(string path, long size = 10) =>
            new(path, false, size, 1_788_000_000_000);
        static Entry DirectoryEntry(string path) =>
            new(path, true, 0, 1_788_000_000_000);

        var target = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["old-v23.pptx"] = FileEntry("old-v23.pptx"),
            ["keep.txt"] = FileEntry("keep.txt"),
            ["old-dir"] = DirectoryEntry("old-dir"),
            [".git"] = DirectoryEntry(".git"),
            [".git/objects/old"] = FileEntry(".git/objects/old", 20),
        };
        var source = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["keep.txt"] = FileEntry("keep.txt"),
        };

        var changes = BootstrapService.BuildTargetCleanupChanges(
            target,
            source,
            ChangeFlow.RemoteToLocal);

        changes.Select(change => change.Path).Should().BeEquivalentTo(
            ["old-v23.pptx", "old-dir"]);
        changes.Should().OnlyContain(change =>
            change.Kind == ChangeKind.Delete &&
            change.Flow == ChangeFlow.RemoteToLocal);
    }

    [Fact]
    public void FormatLocalTarFailure_IncludesTarDiagnostic()
    {
        BootstrapService.FormatLocalTarFailure(1, "tar: Cannot open: Permission denied")
            .Should().Be("本地解压失败（exit=1）：tar: Cannot open: Permission denied");

        BootstrapService.FormatLocalTarFailure(1, "  \r\n")
            .Should().Be("本地解压失败（exit=1）");
    }

    // ---------- 进度加权 ----------

    [Fact]
    public void Progress_WeightsThreePhases()
    {
        var packing = new BootstrapProgress(BootstrapPhase.Packing, "");
        var transferHalf = new BootstrapProgress(
            BootstrapPhase.Transferring, "", CompletedBytes: 50, TotalBytes: 100);
        var extractDone = new BootstrapProgress(
            BootstrapPhase.Extracting, "", CompletedItems: 10, TotalItems: 10);
        var committing = new BootstrapProgress(BootstrapPhase.Committing, "");

        packing.OverallFraction.Should().BeApproximately(0.05, 0.001);
        transferHalf.OverallFraction.Should().BeApproximately(0.45, 0.001);   // 0.15 + 0.6*0.5
        extractDone.OverallFraction.Should().BeApproximately(0.95, 0.001);    // 0.75 + 0.2*1
        committing.OverallFraction.Should().Be(1.0);
    }

    [Fact]
    public void Progress_HandlesUnknownTotal()
    {
        // tar.gz 流式传输时总量未知
        var p = new BootstrapProgress(BootstrapPhase.Transferring, "", CompletedBytes: 999);
        p.OverallFraction.Should().BeApproximately(0.15, 0.001);
    }

    [Fact]
    public void Progress_ClampsOverflow()
    {
        // 估算值偏小导致实际超过总量
        var p = new BootstrapProgress(
            BootstrapPhase.Transferring, "", CompletedBytes: 200, TotalBytes: 100);
        p.OverallFraction.Should().BeApproximately(0.75, 0.001);
    }

    // ---------- 原子落位 ----------

    [Fact]
    public void MoveContentsUp_MovesFilesAndDirectories()
    {
        var tmp = Path.Combine(_root, ".serversync-tmp-abc");
        Directory.CreateDirectory(Path.Combine(tmp, "src", "deep"));
        File.WriteAllText(Path.Combine(tmp, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(tmp, "src", "b.txt"), "world");
        File.WriteAllText(Path.Combine(tmp, "src", "deep", "c.txt"), "!");
        Directory.CreateDirectory(Path.Combine(tmp, "emptydir"));

        BootstrapService.MoveContentsUp(tmp, _root);

        Directory.Exists(tmp).Should().BeFalse();          // 临时目录已清除
        File.Exists(Path.Combine(_root, "a.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "src", "b.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "src", "deep", "c.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "emptydir")).Should().BeTrue();

        File.ReadAllText(Path.Combine(_root, "a.txt")).Should().Be("hello");
    }

    [Fact]
    public void MoveContentsUp_OverwritesExistingTargets()
    {
        var tmp = Path.Combine(_root, ".serversync-tmp-xyz");
        Directory.CreateDirectory(tmp);
        File.WriteAllText(Path.Combine(tmp, "dup.txt"), "new");
        File.WriteAllText(Path.Combine(_root, "dup.txt"), "old");

        BootstrapService.MoveContentsUp(tmp, _root);

        File.ReadAllText(Path.Combine(_root, "dup.txt")).Should().Be("new");
    }

    [Fact]
    public void MoveContentsUp_ReplacesConflictingFileAndDirectoryTypes()
    {
        var fileSource = Path.Combine(_root, ".serversync-tmp-file");
        Directory.CreateDirectory(fileSource);
        File.WriteAllText(Path.Combine(fileSource, "same"), "file");
        Directory.CreateDirectory(Path.Combine(_root, "same"));
        File.WriteAllText(Path.Combine(_root, "same", "old.txt"), "old");

        BootstrapService.MoveContentsUp(fileSource, _root);

        File.ReadAllText(Path.Combine(_root, "same")).Should().Be("file");

        var directorySource = Path.Combine(_root, ".serversync-tmp-directory");
        Directory.CreateDirectory(directorySource);
        Directory.CreateDirectory(Path.Combine(directorySource, "same"));
        File.WriteAllText(Path.Combine(directorySource, "same", "new.txt"), "new");
        File.WriteAllText(Path.Combine(_root, "same"), "file");

        BootstrapService.MoveContentsUp(directorySource, _root);

        File.ReadAllText(Path.Combine(_root, "same", "new.txt")).Should().Be("new");
    }

    [Fact]
    public void MoveContentsUp_HandlesChineseNames()
    {
        var tmp = Path.Combine(_root, ".serversync-tmp-cn");
        Directory.CreateDirectory(Path.Combine(tmp, "中文目录"));
        File.WriteAllText(Path.Combine(tmp, "中文目录", "文件.txt"), "内容");

        BootstrapService.MoveContentsUp(tmp, _root);

        File.Exists(Path.Combine(_root, "中文目录", "文件.txt")).Should().BeTrue();
    }

    // ---------- 时间戳还原 ----------

    [Fact]
    public void RestoreAttributes_RestoresFileMtime()
    {
        var target = new DateTimeOffset(2026, 3, 15, 10, 30, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(_root, "a.txt"), "x");

        var manifest = Manifest.From(
            [new Entry("a.txt", false, 1, target.ToUnixTimeMilliseconds())],
            "/x", "zip", "7z", timestampsReliable: false);

        var warnings = new List<string>();
        var restored = BootstrapService.RestoreAttributes(_root, manifest, warnings);

        restored.Should().Be(1);
        var actual = File.GetLastWriteTimeUtc(Path.Combine(_root, "a.txt"));
        actual.Should().BeCloseTo(target.UtcDateTime, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RestoreAttributes_SetsDirectoriesAfterFiles()
    {
        // 写文件会更新父目录 mtime，故目录必须最后设 —— 否则被覆盖
        var dirTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sub = Path.Combine(_root, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "f.txt"), "x");

        var manifest = Manifest.From(
            [
                new Entry("sub", true, 0, dirTime.ToUnixTimeMilliseconds()),
                new Entry("sub/f.txt", false, 1, dirTime.ToUnixTimeMilliseconds()),
            ],
            "/x", "zip", "7z", false);

        BootstrapService.RestoreAttributes(_root, manifest, []);

        Directory.GetLastWriteTimeUtc(sub)
            .Should().BeCloseTo(dirTime.UtcDateTime, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RestoreAttributes_SkipsMissingFiles()
    {
        var manifest = Manifest.From(
            [new Entry("gone.txt", false, 1, 1_788_000_000_000)],
            "/x", "zip", "7z", false);

        var warnings = new List<string>();
        BootstrapService.RestoreAttributes(_root, manifest, warnings)
            .Should().Be(0);
        warnings.Should().BeEmpty();      // 文件不存在不算失败
    }

    [Fact]
    public void RestoreAttributes_SkipsSymlinks()
    {
        // 符号链接的 mtime 语义特殊，不做还原
        var manifest = Manifest.From(
            [new Entry("link", false, 0, 1_788_000_000_000,
                IsSymlink: true, LinkTarget: "target")],
            "/x", "zip", "7z", false);

        BootstrapService.RestoreAttributes(_root, manifest, []).Should().Be(0);
    }
}
