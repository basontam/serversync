using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Platform;
using ServerSync.Core.Scanning;
using ServerSync.Core.Observability;
using ServerSync.Core.Terminal;
using Xunit;

namespace ServerSync.Tests;

public class RemoteScannerTests
{
    /// <summary>实测样本：取自 managed-example 真实 find -printf 输出（2026-08-31）。</summary>
    private const string RealFindOutput =
        "d\t4096\t1788182892.0164198700\t775\t\t./empty\n" +
        "d\t4096\t1788182892.0144198870\t775\t\t./sub\n" +
        "f\t1\t1788182892.0144198870\t664\t\t./sub/中文.txt\n" +
        "f\t3\t1788182892.0144198870\t664\t\t./a.txt\n" +
        "l\t5\t1788182892.0174198620\t777\ta.txt\t./link.txt\n";

    [Fact]
    public void ParseFindOutput_HandlesRealSample()
    {
        var entries = RemoteScanner.ParseFindOutput(RealFindOutput);

        entries.Should().HaveCount(5);

        // 文件
        entries["a.txt"].IsDir.Should().BeFalse();
        entries["a.txt"].Size.Should().Be(3);
        entries["a.txt"].UnixMode.Should().Be(0b110_110_100);   // 0664

        // 中文路径
        entries.Should().ContainKey("sub/中文.txt");
        entries["sub/中文.txt"].Size.Should().Be(1);

        // 空目录必须被捕获
        entries["empty"].IsDir.Should().BeTrue();
        entries["empty"].Size.Should().Be(0);       // 目录大小归零，避免污染统计

        // 符号链接
        entries["link.txt"].IsSymlink.Should().BeTrue();
        entries["link.txt"].LinkTarget.Should().Be("a.txt");
    }

    [Fact]
    public void ParseFindOutput_StripsLeadingDotSlash() =>
        RemoteScanner.ParseFindOutput("f\t10\t1700000000.0\t644\t\t./src/a.txt\n")
            .Should().ContainKey("src/a.txt");

    [Fact]
    public void ParseFindOutput_HandlesPathWithTab()
    {
        // 路径含 \t：只切前 5 个分隔符，路径列保持完整
        var line = "f\t10\t1700000000.0\t644\t\t./we\tird.txt\n";
        var entries = RemoteScanner.ParseFindOutput(line);

        entries.Should().ContainSingle();
        entries.Keys.Single().Should().Be("we\tird.txt");
    }

    [Fact]
    public void ParseFindOutput_SkipsMalformedLines()
    {
        var entries = RemoteScanner.ParseFindOutput(
            "garbage\n" +
            "f\t10\t1700000000.0\t644\t\t./ok.txt\n" +
            "\n" +
            "too\tfew\tcols\n");

        entries.Should().ContainSingle().And.ContainKey("ok.txt");
    }

    [Fact]
    public void ParseFindOutput_HandlesCrLf() =>
        RemoteScanner.ParseFindOutput("f\t10\t1700000000.0\t644\t\t./a.txt\r\n")
            .Should().ContainKey("a.txt");

    [Fact]
    public void ParseHashOutput_HandlesSha256sumAndShasumFormat()
    {
        var first = new string('a', 64);
        var second = new string('b', 64);
        var hashes = RemoteScanner.ParseHashOutput(
            $"{first} *./src/a.txt\n{second}  ./src/b.txt\n");

        hashes.Should().HaveCount(2);
        hashes["src/a.txt"].Should().Equal(Convert.FromHexString(first));
        hashes["src/b.txt"].Should().Equal(Convert.FromHexString(second));
    }

    // ---------- 时间戳解析 ----------

    [Theory]
    [InlineData("1788182892.0164198700", 1788182892016L)]
    [InlineData("1788182892.9999999999", 1788182892999L)]
    [InlineData("1700000000.0", 1700000000000L)]
    [InlineData("1700000000", 1700000000000L)]
    [InlineData("1700000000.5", 1700000000500L)]
    [InlineData("1700000000.05", 1700000000050L)]
    [InlineData("1700000000.005", 1700000000005L)]
    public void ParseEpochToMs_PreservesSubSecond(string epoch, long expected) =>
        RemoteScanner.ParseEpochToMs(epoch).Should().Be(expected);

    [Fact]
    public void ParseEpochToMs_HandlesGarbage() =>
        RemoteScanner.ParseEpochToMs("not-a-number").Should().Be(0);

    // ---------- find 命令构造 ----------

    [Fact]
    public void BuildFindCommand_AlwaysIncludesBuiltInExcludes()
    {
        var cmd = RemoteScanner.BuildFindCommand("/opt/ws", null);

        cmd.Should().Contain("find . -xdev -mindepth 1");
        cmd.Should().Contain(".serversync-trash");
        cmd.Should().Contain(".serversync-tmp-*");
        cmd.Should().Contain("-prune");
    }

    [Fact]
    public void BuildFindCommand_QuotesPathWithSpaces()
    {
        var cmd = RemoteScanner.BuildFindCommand("/opt/my ws", null);
        cmd.Should().Contain("'/opt/my ws'");
    }

    [Fact]
    public void BuildFindCommand_EscapesSingleQuote()
    {
        var cmd = RemoteScanner.BuildFindCommand("/opt/it's", null);
        cmd.Should().Contain(@"'/opt/it'\''s'");
    }

    [Fact]
    public void BuildFindCommand_IncludesAllThreeTypes()
    {
        var cmd = RemoteScanner.BuildFindCommand("/x", null);

        cmd.Should().Contain("-type f");
        cmd.Should().Contain("-type d");     // 空目录必须枚举
        cmd.Should().Contain("-type l");     // 软链
    }

    [Fact]
    public void BuildHashCommand_QuotesRootAndRelativePaths()
    {
        var cmd = RemoteScanner.BuildHashCommand(
            "/opt/my ws",
            ["a file.txt", "it's.txt"]);

        cmd.Should().Contain("cd '/opt/my ws'");
        cmd.Should().Contain("'a file.txt'");
        cmd.Should().Contain("'it'\\''s.txt'");
        cmd.Should().Contain("sha256sum");
        cmd.Should().Contain("shasum");
        cmd.Should().Contain("sed -e 's/\\r$//'");
        cmd.Should().Contain("for p in");
        cmd.Should().Contain("status=0");
        cmd.Should().Contain("No such file");
        cmd.Should().Contain("exit \"$status\"");
    }

    [Fact]
    public void BuildFindCommand_MergesUserRules()
    {
        var cmd = RemoteScanner.BuildFindCommand("/x", ["node_modules", "dist"]);

        cmd.Should().Contain("'node_modules'");
        cmd.Should().Contain("'dist'");
    }

    [Fact]
    public void BuildFindCommand_DoesNotPruneGitMetadata()
    {
        var cmd = RemoteScanner.BuildFindCommand("/x", [".git", "node_modules"]);

        cmd.Should().NotContain("-name '.git'");
        cmd.Should().Contain("-name 'node_modules'");
    }

    [Fact]
    public void BuildFindCommand_CanPruneGitMetadataForWorktreeScan()
    {
        var cmd = RemoteScanner.BuildFindCommand(
            "/x", ["node_modules"], includeGitMetadata: false);

        cmd.Should().Contain("-name '.git'");
        cmd.Should().Contain("-name 'node_modules'");
    }

    [Fact]
    public void ShellQuote_EscapesCorrectly()
    {
        RemoteScanner.ShellQuote("plain").Should().Be("'plain'");
        RemoteScanner.ShellQuote("it's").Should().Be(@"'it'\''s'");
        RemoteScanner.ShellQuote("$(whoami)").Should().Be("'$(whoami)'");
    }

    // ---------- 扫描结果统计 ----------

    [Fact]
    public void ScanResult_ComputesStats()
    {
        var entries = RemoteScanner.ParseFindOutput(RealFindOutput);
        var result = new RemoteScanResult(entries, RootExists: true, UsedFallback: false);

        result.DirCount.Should().Be(2);
        result.FileCount.Should().Be(3);      // 2 文件 + 1 软链
        result.TotalBytes.Should().Be(9);     // 1 + 3 + 5
        result.IsEmpty.Should().BeFalse();
    }

    [Fact]
    public void ScanResult_EmptyIsDetected() =>
        new RemoteScanResult([], true, false).IsEmpty.Should().BeTrue();
}

public class RemoteCapabilitiesTests
{
    private static RemoteCapabilities Caps(
        bool tar = true, bool gzip = true, bool zstd = false,
        bool zip = false, bool sevenZip = false, long freeKb = 10_000_000) =>
        new(tar, gzip, zstd, zip, sevenZip, HasTmux: true,
            SupportsFindPrintf: true, FreeSpaceKb: freeKb);

    [Fact]
    public void ChooseFormat_PrefersTarGz() =>
        Caps().ChooseFormat(ArchiveFormat.Auto).Should().Be(ArchiveFormat.TarGz);

    [Fact]
    public void ChooseFormat_RespectsSupportedPreference() =>
        Caps(zstd: true).ChooseFormat(ArchiveFormat.TarZst).Should().Be(ArchiveFormat.TarZst);

    [Fact]
    public void ChooseFormat_IgnoresUnsupportedPreference()
    {
        // 偏好 zip 但远端无 zip/7z → 回退 tar.gz
        Caps(zip: false, sevenZip: false)
            .ChooseFormat(ArchiveFormat.Zip).Should().Be(ArchiveFormat.TarGz);
    }

    [Fact]
    public void ChooseFormat_FallsBackToZipWhenNoTar() =>
        Caps(tar: false, gzip: false, zip: true)
            .ChooseFormat(ArchiveFormat.Auto).Should().Be(ArchiveFormat.Zip);

    [Fact]
    public void Supports_ChecksZipViaSevenZip() =>
        Caps(sevenZip: true).Supports(ArchiveFormat.Zip).Should().BeTrue();

    [Fact]
    public void HasRoomForArchive_AccountsForCompressionAndMargin()
    {
        // 1GB 源 → 预估包 400MB × 1.2 = 480MB
        var enough = Caps(freeKb: 1_000_000);        // ~1GB 可用
        var tight = Caps(freeKb: 100_000);           // ~100MB 可用

        enough.HasRoomForArchive(1_000_000_000).Should().BeTrue();
        tight.HasRoomForArchive(1_000_000_000).Should().BeFalse();
    }
}

public class LocalScannerTests : IDisposable
{
    private readonly string _root;
    private readonly LocalScanner _scanner = new();

    public LocalScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"sslocal-{Guid.NewGuid():N}");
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
            // 清理失败不影响测试结论
        }
    }

    private void Write(string rel, string content = "x")
    {
        var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void MakeDir(string rel) =>
        Directory.CreateDirectory(Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void Scan_FindsFilesAndDirectories()
    {
        Write("a.txt", "hello");
        Write("src/index.js", "code");
        MakeDir("emptydir");

        var result = _scanner.Scan(_root);

        result.RootExists.Should().BeTrue();
        result.Entries.Should().ContainKey("a.txt");
        result.Entries.Should().ContainKey("src/index.js");
        result.Entries.Should().ContainKey("src");
        result.Entries.Should().ContainKey("emptydir");   // 空目录必须捕获

        result.Entries["emptydir"].IsDir.Should().BeTrue();
        result.Entries["a.txt"].Size.Should().Be(5);
    }

    [Fact]
    public void Scan_IncludesDotFiles()
    {
        // 关键：.env / .gitignore 在 Windows 上常被标隐藏，
        // 若沿用 AttributesToSkip 默认值会被静默漏掉
        Write(".env", "SECRET=1");
        Write(".gitignore", "bin/");

        var result = _scanner.Scan(_root);

        result.Entries.Should().ContainKey(".env");
        result.Entries.Should().ContainKey(".gitignore");
    }

    [Fact]
    public void Scan_IncludesGitMetadata()
    {
        Write(".git/HEAD", "ref: refs/heads/main");
        Write(".git/refs/heads/main", "abcdef");

        var result = _scanner.Scan(_root);

        result.Entries.Should().ContainKey(".git");
        result.Entries.Should().ContainKey(".git/HEAD");
        result.Entries.Should().ContainKey(".git/refs/heads/main");
    }

    [Fact]
    public void Scan_CanLeaveGitMetadataToHistoryBridge()
    {
        Write(".git/HEAD", "ref: refs/heads/main");
        Write("src/main.cs", "class Main {}");

        var result = _scanner.Scan(_root, includeGitMetadata: false);

        result.Entries.Should().ContainKey("src/main.cs");
        result.Entries.Keys.Should().NotContain(path =>
            path.Equals(".git", StringComparison.Ordinal) ||
            path.StartsWith(".git/", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_IncludesHiddenAttributeFiles()
    {
        Write("hidden.txt");
        File.SetAttributes(Path.Combine(_root, "hidden.txt"), FileAttributes.Hidden);

        _scanner.Scan(_root).Entries.Should().ContainKey("hidden.txt");
    }

    [Fact]
    public void Scan_HandlesChinesePaths()
    {
        Write("中文目录/文件.txt", "内容");

        var result = _scanner.Scan(_root);

        result.Entries.Should().ContainKey("中文目录/文件.txt");
        result.Entries.Should().ContainKey("中文目录");
    }

    [Fact]
    public void Scan_AppliesExcludeRules()
    {
        Write("keep.txt");
        Write("node_modules/pkg/index.js");
        Write("dist/bundle.js");

        var result = _scanner.Scan(_root, ["node_modules", "dist"]);

        result.Entries.Should().ContainKey("keep.txt");
        result.Entries.Keys.Should().NotContain(k => k.StartsWith("node_modules", StringComparison.Ordinal));
        result.Entries.Keys.Should().NotContain(k => k.StartsWith("dist", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_ReportsFinalEntryCountAfterPrunedTraversal()
    {
        Write("keep.txt");
        Write("keep/sub/file.txt");
        Write("node_modules/pkg/index.js");
        MakeDir("empty");
        var reports = new List<int>();

        var result = _scanner.Scan(
            _root,
            ["node_modules"],
            progress: p => reports.Add(p.EntryCount));

        reports.Should().NotBeEmpty();
        reports[^1].Should().Be(result.Entries.Count);
        result.Entries.Keys.Should().NotContain(k =>
            k.StartsWith("node_modules", StringComparison.Ordinal));
    }

    [Fact]
    public void Scan_AlwaysExcludesBuiltIns()
    {
        // 回收站与临时目录在同步根内部，不排除会被双向同步导致无限膨胀
        Write(".serversync-trash/20260831-120000-abcd1234/old.txt");
        Write(".serversync-manifest.jsonl");
        Write("normal.txt");

        var result = _scanner.Scan(_root);

        result.Entries.Should().ContainKey("normal.txt");
        result.Entries.Keys.Should().NotContain(k => k.Contains("serversync-trash", StringComparison.Ordinal));
        result.Entries.Should().NotContainKey(".serversync-manifest.jsonl");
    }

    [Fact]
    public void Scan_KeepsOfficeOwnerFilesAndReportsLockedContent()
    {
        Write("model/示例模型_v4.xlsx");
        Write("model/~$示例模型_v4.xlsx");
        Write("~$报告.DOCX");
        Write("deck/~$演示.pptx");
        using var locked = new FileStream(Path.Combine(_root, "model", "~$示例模型_v4.xlsx"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        // 不静默排除占用文件；校验必须明确报告未能读取的路径。
        var result = _scanner.Scan(_root, []);
        result.Entries.Should().ContainKey("model/示例模型_v4.xlsx");
        result.Entries.Should().ContainKey("model/~$示例模型_v4.xlsx");
        var hashes = LocalScanner.HashEntries(_root, result.Entries,
            result.Entries.Values.Where(entry => !entry.IsDir).Select(entry => entry.Path));
        hashes.FailedPaths.Should().Contain("model/~$示例模型_v4.xlsx");
        hashes.Hashes.Should().ContainKey("model/示例模型_v4.xlsx");
    }

    [Theory]
    [InlineData("model/~$示例模型_v4.xlsx")]
    [InlineData("model/示例模型_v4.xlsx")]
    public void SyncPreflight_BlocksLockedFilesAndAllowsRetryAfterClosing(string path)
    {
        Write(path, "原始内容");
        var workspace = new Workspace { Name = "占用测试", LocalPath = _root, SshHost = "unused", RemotePath = "/unused" };
        var changes = new[] { new FileChange(ChangeKind.Modify, ChangeFlow.RemoteToLocal, path, false) };
        var check = () => SyncAccessGuard.EnsureLocalAccess(workspace, changes);
        using (var locked = new FileStream(Path.Combine(_root, path), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            check.Should().Throw<IOException>().WithMessage("*" + path + "*请保存并关闭相关文档*");
            Directory.Exists(Path.Combine(_root, ".serversync-trash")).Should().BeFalse();
        }
        check.Should().NotThrow();
        File.ReadAllText(Path.Combine(_root, path)).Should().Be("原始内容");
    }

    [Fact]
    public void Scan_MissingRootIsReported()
    {
        var result = _scanner.Scan(Path.Combine(_root, "nope"));

        result.RootExists.Should().BeFalse();
        result.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Scan_EmptyRootIsDetected() =>
        _scanner.Scan(_root).IsEmpty.Should().BeTrue();

    [Fact]
    public void Scan_ComputesStats()
    {
        Write("a.txt", "12345");
        Write("b.txt", "123");
        MakeDir("d");

        var result = _scanner.Scan(_root);

        result.FileCount.Should().Be(2);
        result.DirCount.Should().Be(1);
        result.TotalBytes.Should().Be(8);
    }

    [Fact]
    public void Scan_MtimeIsUtcMilliseconds()
    {
        Write("a.txt");
        var result = _scanner.Scan(_root);

        var mtime = DateTimeOffset.FromUnixTimeMilliseconds(result.Entries["a.txt"].MtimeMs);
        mtime.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void FindCaseConflicts_DetectsSameNameDifferentCase()
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["Foo.txt"] = new("Foo.txt", false, 1, 0),
            ["foo.txt"] = new("foo.txt", false, 1, 0),
            ["other.txt"] = new("other.txt", false, 1, 0),
        };

        var conflicts = LocalScanner.FindCaseConflicts(entries);

        conflicts.Should().HaveCount(2);
        conflicts.Should().Contain("Foo.txt").And.Contain("foo.txt");
        conflicts.Should().NotContain("other.txt");
    }

    [Fact]
    public void IsLocked_DetectsOpenFile()
    {
        Write("locked.txt");
        var full = Path.Combine(_root, "locked.txt");

        LocalScanner.IsLocked(full).Should().BeFalse();

        using (File.Open(full, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LocalScanner.IsLocked(full).Should().BeTrue();
        }

        LocalScanner.IsLocked(full).Should().BeFalse();
    }

    [Fact]
    public void IsLocked_MissingFileIsNotLocked() =>
        LocalScanner.IsLocked(Path.Combine(_root, "nope.txt")).Should().BeFalse();

    [Fact]
    public void Scan_IntegratesWithDiffScanner()
    {
        // 本地扫描结果可直接喂给 DiffScanner
        Write("a.txt", "local");
        MakeDir("shared");

        var local = _scanner.Scan(_root).Entries;
        var remote = RemoteScanner.ParseFindOutput(
            "d\t4096\t1700000000.0\t775\t\t./shared\n" +
            "f\t6\t1700000000.0\t664\t\t./b.txt\n");

        var plan = new DiffScanner().PlanMerge(DiffScanner.NoBaseline, local, remote);

        // 本地有 a.txt、远端有 b.txt，shared 两边都有
        plan.Changes.Should().Contain(c => c.Path == "a.txt" && c.Flow == ChangeFlow.LocalToRemote);
        plan.Changes.Should().Contain(c => c.Path == "b.txt" && c.Flow == ChangeFlow.RemoteToLocal);
    }

    [Fact]
    public void HashEntries_ComputesSha256ForSelectedFiles()
    {
        Write("hash.txt", "hello");
        var scan = _scanner.Scan(_root);

        var result = LocalScanner.HashEntries(_root, scan.Entries, ["hash.txt"]);

        result.FailedPaths.Should().BeEmpty();
        result.Hashes["hash.txt"]
            .Should().Equal(Convert.FromHexString(
                "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"));
    }
}

public class TtmuxLauncherTests
{
    private static Workspace Ws() => new()
    {
        Name = "my project",
        SshHost = "example-host",
        LocalPath = @"D:\code\my project",
        RemotePath = "/opt/ws/my project",
        RemoteSessionId = "crw-demo",
    };

    [Fact]
    public void BuildRemoteCommand_ReusesExistingSessionWithoutDroppingResumeCommand()
    {
        var cmd = TtmuxLauncher.BuildRemoteCommand(Ws());

        // 已有 tmux 会话时，new-session -A 会静默忽略后面的 Claude 命令；
        // 现在只在旧 pane 是 shell 时重发恢复命令，否则直接 attach。
        cmd.Should().Contain("tmux has-session -t");
        cmd.Should().Contain("tmux send-keys");
        cmd.Should().Contain("tmux attach-session -t");
        cmd.Should().Contain("tmux new-session -s");
        cmd.Should().Contain("ssh -t");
        cmd.Should().Contain("mkdir -p");
    }

    [Fact]
    public void BuildRemoteCommand_QuotesPathsWithSpaces()
    {
        // RemotePath 既是同步根也是 Claude 工作目录，且外层命令必须适配 PowerShell。
        var cmd = TtmuxLauncher.BuildRemoteCommand(Ws());
        cmd.Should().Contain("mkdir -p ''/opt/ws/my project''");
        cmd.Should().Contain("-c ''/opt/ws/my project''");
    }

    [Fact]
    public void BuildRemoteCommand_EscapesSingleQuoteInPath()
    {
        var ws = Ws();
        ws.RemotePath = "/opt/it's";

        var cmd = TtmuxLauncher.BuildRemoteCommand(ws);

        // 远端命令的 POSIX 引号再经过一层 PowerShell 引号，不能直接把 POSIX
        // 的 POSIX 单引号转义序列当作 PowerShell 语法。
        cmd.Should().NotContain("/opt/it's ");
        cmd.Should().Contain("/opt/it");
        cmd.Should().StartWith("ssh -t 'example-host' '");

        // 单层引用的正确性单独验证
        TtmuxLauncher.Q("/opt/it's").Should().Be(@"'/opt/it'\''s'");
    }

    [Fact]
    public void BuildRemoteCommand_UsesRemotePathAsTmuxCwd()
    {
        // 未配置子目录时直接使用 RemotePath，不能隐式追加 /claude。
        var cmd = TtmuxLauncher.BuildRemoteCommand(Ws());
        cmd.Should().Contain("-c");
        cmd.Should().Contain("mkdir -p");
        cmd.Should().Contain("-c ''/opt/ws/my project''");
        cmd.Should().NotContain("/opt/ws/my project/claude");
    }

    [Fact]
    public void BuildRemoteCommand_CustomClaudeWorkingDirIsRespected()
    {
        var ws = Ws();
        ws.ClaudeWorkingDir = "claude-session";
        var cmd = TtmuxLauncher.BuildRemoteCommand(ws);
        cmd.Should().Contain("claude-session");
        cmd.Should().Contain("mkdir -p");
    }

    [Fact]
    public void BuildRemoteCommand_StripsLeadingAndTrailingSlashes()
    {
        var ws = Ws();
        ws.ClaudeWorkingDir = "/claude/";
        TtmuxLauncher.BuildRemoteCommand(ws).Should().Contain("claude");
    }

    [Fact]
    public void BuildRemoteCommand_UsesImportedManagedPathWithoutSuffix()
    {
        // 模拟 managed-example 的真实配置：目录已经是 /workspace/managed-example。
        var ws = Ws();
        ws.RemotePath = "/srv/example/managed-example";
        ws.ClaudeWorkingDir = string.Empty;
        var cmd = TtmuxLauncher.BuildRemoteCommand(ws);

        cmd.Should().Contain("/srv/example/managed-example");
        cmd.Should().Contain("mkdir -p");
        cmd.Should().NotContain("/srv/example/managed-example/claude");
    }

    [Fact]
    public void BuildRemoteCommand_PreservesContainerRuntimeRestrictions()
    {
        var cmd = TtmuxLauncher.BuildRemoteCommand(Ws());

        cmd.Should().Contain("/usr/local/bin/run-managed-claude");
        cmd.Should().Contain("sudo -n");
        TtmuxLauncher.BuildClaudeLaunchCommand("claude")
            .Should().Contain("else exec 'claude'; fi");
    }

    [Fact]
    public void BuildRemoteCommand_ResumesConfiguredClaudeSession()
    {
        var ws = Ws();
        ws.ClaudeSessionId = "abc-123";

        var remoteCommand = TtmuxLauncher.BuildRemoteCommand(ws);
        remoteCommand.Should().Contain("--resume");
        remoteCommand.Should().Contain("abc-123");
        TtmuxLauncher.BuildClaudeLaunchCommand("claude", "abc-123")
            .Should().Contain("--resume 'abc-123'");
    }

    [Fact]
    public void BuildClaudeLaunchCommand_UsesManagedManagedLauncherEntrypoint()
    {
        var command = TtmuxLauncher.BuildClaudeLaunchCommand("claude-managed", "abc-123");

        command.Should().Contain("/usr/local/bin/claude-managed");
        command.Should().Contain("--resume 'abc-123'");
        command.Should().NotContain("run-managed-claude 'claude-managed'");
    }

    [Fact]
    public void BuildRemoteCommand_UsesPathScopedSessionWhenRemoteSessionIsBlank()
    {
        var ws = Ws();
        ws.RemoteSessionId = "";

        // 未指定会话 ID 时按主机和远端目录生成合法且稳定的 tmux 名。
        var sessionId = ws.EffectiveRemoteSessionId;
        sessionId.Should().StartWith("serversync-example-host-my-project-");
        TtmuxLauncher.BuildRemoteCommand(ws).Should().Contain(sessionId);
    }

    [Fact]
    public void EffectiveRemoteSessionId_IsolatedByRemotePath()
    {
        var first = Ws();
        first.RemoteSessionId = "";
        var second = Ws();
        second.RemoteSessionId = "";
        second.RemotePath = "/opt/ws/example-project";

        first.EffectiveRemoteSessionId.Should().NotBe(second.EffectiveRemoteSessionId);
    }

    [Fact]
    public void EffectiveRemoteSessionId_TreatsLegacyHostNameAsAutomatic()
    {
        var ws = Ws();
        ws.SshHost = "managed-example";
        ws.RemoteSessionId = "managed-example";

        ws.EffectiveRemoteSessionId.Should().StartWith("serversync-managed-example-my-project-");
    }

    [Theory]
    [InlineData("crw-demo", "crw-demo")]
    [InlineData("My Project", "my-project")]
    [InlineData("a/b:c", "a-b-c")]
    [InlineData("中文名", "claude")]          // 全非法字符 → 兜底
    [InlineData("", "claude")]
    [InlineData("--multi--dash--", "multi-dash")]
    public void SafeTmuxId_SanitizesNames(string raw, string expected) =>
        TtmuxLauncher.SafeTmuxId(raw).Should().Be(expected);

    [Fact]
    public void Q_EscapesForPosixShell()
    {
        TtmuxLauncher.Q("plain").Should().Be("'plain'");
        TtmuxLauncher.Q("with space").Should().Be("'with space'");
        TtmuxLauncher.Q("it's").Should().Be(@"'it'\''s'");
        TtmuxLauncher.Q("$(rm -rf /)").Should().Be("'$(rm -rf /)'");
    }

    [Fact]
    public void PowerShellQuote_EscapesOuterCommandSafely()
    {
        TtmuxLauncher.PowerShellQuote("a'b")
            .Should().Be("'a''b'");
        TtmuxLauncher.BuildPowerShellSshCommand(
                "example-host", "mkdir -p '/opt/ws/managed-example'")
            .Should().Be("ssh -t 'example-host' 'mkdir -p ''/opt/ws/managed-example'''");
    }

    [Fact]
    public async Task PingAsync_ReturnsFalseWhenPipeMissing()
    {
        var client = new TtmuxPipeClient("ttmux-nonexistent-" + Guid.NewGuid().ToString("N"));
        (await client.PingAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task OpenClaudeAsync_FailsGracefullyWithoutTtmux()
    {
        var launcher = new TtmuxLauncher(ttmuxPath: null);

        // ToolLocator 可能在本机找到 ttmux；仅当确实没有时才断言失败信息
        if (launcher.TtmuxPath is null)
        {
            var result = await launcher.OpenClaudeAsync(Ws());
            result.Success.Should().BeFalse();
            result.Message.Should().Contain("ttmux");
        }
    }

    [Fact]
    public void EffectiveTtmuxWorkspace_NamespacesByDefault() =>
        Ws().EffectiveTtmuxWorkspace.Should().Be("serversync/my project");

    // ----- RemoteDirectoryBrowser.CreateSubdirAsync -----

    // ----- RemoteDirectoryBrowser.ValidateSubdirName / CreateSubdirAsync -----
    // 参数校验抽到静态同步方法 ValidateSubdirName，便于直接 Assert.Throws 捕获
    // （xUnit 禁止 Assert.Throws 接收 async lambda）。ssh 缺失等异步错误走 ThrowsAsync。

    [Fact]
    public void ValidateSubdirName_RejectsEmpty() =>
        Xunit.Assert.Throws<ArgumentException>(
            () => RemoteDirectoryBrowser.ValidateSubdirName(""));

    [Fact]
    public void ValidateSubdirName_RejectsWhitespace() =>
        Xunit.Assert.Throws<ArgumentException>(
            () => RemoteDirectoryBrowser.ValidateSubdirName("   "));

    [Theory]
    [InlineData("sub/with/slash")]
    [InlineData("with space")]
    [InlineData("with$danger")]
    [InlineData("中文")]
    public void ValidateSubdirName_RejectsInvalidChars(string name) =>
        Xunit.Assert.Throws<ArgumentException>(
            () => RemoteDirectoryBrowser.ValidateSubdirName(name));

    [Theory]
    [InlineData("my-project")]
    [InlineData("project.v2")]
    [InlineData("a")]
    [InlineData("test_underscore")]
    public void ValidateSubdirName_AcceptsValidName(string name) =>
        RemoteDirectoryBrowser.ValidateSubdirName(name);   // 不抛即可

    // CreateSubdirAsync 的"合法名字→走 IO 流程"在真机测试覆盖（需要 managed-example 免密），
    // 这里只测 ValidateSubdirName 同步校验。
}
