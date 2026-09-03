using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Safety;
using Xunit;

namespace ServerSync.Tests;

public class DeleteGuardTests
{
    private static readonly DeleteGuardPolicy Policy = new()
    {
        CountThreshold = 20,
        RatioThreshold = 0.10,
        BaselineInvalidRatio = 0.80,
    };

    private static FileChange Del(string path) =>
        new(ChangeKind.Delete, ChangeFlow.LocalToRemote, path, IsDir: false);

    private static FileChange Add(string path) =>
        new(ChangeKind.Add, ChangeFlow.LocalToRemote, path, IsDir: false);

    // ---------- 事后告警（实时模式）：直接用 Mutagen 的 files 字段 ----------

    [Fact]
    public void CheckFileDrop_NoDropIsClean()
    {
        DeleteGuard.CheckFileDrop(1000, 1000, Policy).IsSuspicious.Should().BeFalse();
        DeleteGuard.CheckFileDrop(1000, 1200, Policy).IsSuspicious.Should().BeFalse();
    }

    [Fact]
    public void CheckFileDrop_SmallDropIsClean()
    {
        // 1000 → 995：5 个，未过 20 个阈值，比例 0.5% 也未过 10%
        var v = DeleteGuard.CheckFileDrop(1000, 995, Policy);
        v.IsSuspicious.Should().BeFalse();
        v.DroppedCount.Should().Be(5UL);
    }

    [Fact]
    public void CheckFileDrop_CountThresholdTriggers()
    {
        // 大仓库：10000 → 9970，30 个超阈值，但比例仅 0.3%
        var v = DeleteGuard.CheckFileDrop(10000, 9970, Policy);
        v.IsSuspicious.Should().BeTrue();
        v.DroppedCount.Should().Be(30UL);
        v.Reason.Should().Contain("30");
    }

    [Fact]
    public void CheckFileDrop_RatioThresholdTriggers()
    {
        // 小仓库：100 → 88，12 个未过 20 个阈值，但 12% 超过 10%
        var v = DeleteGuard.CheckFileDrop(100, 88, Policy);
        v.IsSuspicious.Should().BeTrue();
        v.DroppedRatio.Should().BeApproximately(0.12, 0.001);
    }

    [Fact]
    public void CheckFileDrop_ZeroPreviousIsIgnored() =>
        DeleteGuard.CheckFileDrop(0, 0, Policy).IsSuspicious.Should().BeFalse();

    // ---------- 事前拦截（手动 / 镜像模式） ----------

    [Fact]
    public void Evaluate_FewDeletesIsOk()
    {
        var changes = new List<FileChange> { Del("a.txt"), Del("b.txt"), Add("c.txt") };
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 500, Policy);

        r.Level.Should().Be(SafetyLevel.Ok);
        r.DeleteCount.Should().Be(2);
        r.RequiredConfirmationToken.Should().BeNull();
    }

    [Fact]
    public void Evaluate_ManyDeletesNeedsConfirmation()
    {
        var changes = Enumerable.Range(0, 25).Select(i => Del($"f{i}.txt")).ToList();
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 5000, Policy);

        r.Level.Should().Be(SafetyLevel.NeedsConfirmation);
        r.DeleteCount.Should().Be(25);
    }

    [Fact]
    public void Evaluate_HighRatioNeedsConfirmation()
    {
        // 只删 15 个（未过 20），但目标端总共 100 个 → 15% 超过 10%
        var changes = Enumerable.Range(0, 15).Select(i => Del($"f{i}.txt")).ToList();
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 100, Policy);

        r.Level.Should().Be(SafetyLevel.NeedsConfirmation);
        r.DeleteRatio.Should().BeApproximately(0.15, 0.001);
    }

    [Fact]
    public void Evaluate_RootConfigDeleteAlwaysNeedsConfirmation()
    {
        // 只删 1 个文件，但它是根级 package.json
        var changes = new List<FileChange> { Del("package.json") };
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 5000, Policy);

        r.Level.Should().Be(SafetyLevel.NeedsConfirmation);
        r.RootConfigDeletes.Should().ContainSingle().Which.Should().Be("package.json");
    }

    [Fact]
    public void Evaluate_NestedConfigFileIsNotProtected()
    {
        // 子目录里的 package.json 不算根级
        var changes = new List<FileChange> { Del("packages/sub/package.json") };
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 5000, Policy);

        r.RootConfigDeletes.Should().BeEmpty();
        r.Level.Should().Be(SafetyLevel.Ok);
    }

    [Fact]
    public void Evaluate_GlobPatternMatchesSln()
    {
        var changes = new List<FileChange> { Del("MyApp.sln") };
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 5000, Policy);

        r.RootConfigDeletes.Should().ContainSingle();
    }

    [Fact]
    public void Evaluate_SensitiveHitsBlockExecution()
    {
        var changes = new List<FileChange> { Add(".env.local") };
        var r = DeleteGuard.Evaluate(
            changes, targetTotalFiles: 500, Policy, sensitiveHits: [".env.local"]);

        r.Level.Should().Be(SafetyLevel.Blocked);   // 阻断，不是仅确认
    }

    [Fact]
    public void Evaluate_BaselineSuspectWhenMostFilesChanged()
    {
        // 90 个变更 / 100 个总数 = 90% ≥ 80% → 疑似目录被重建
        var changes = Enumerable.Range(0, 90).Select(i => Del($"f{i}.txt")).ToList();
        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 100, Policy);

        r.BaselineSuspect.Should().BeTrue();
        r.Level.Should().Be(SafetyLevel.NeedsConfirmation);
    }

    [Fact]
    public void Evaluate_ExcludedChangesAreIgnored()
    {
        var changes = Enumerable.Range(0, 25).Select(i => Del($"f{i}.txt")).ToList();
        foreach (var c in changes)
        {
            c.IsExcluded = true;      // 用户全部勾掉
        }

        var r = DeleteGuard.Evaluate(changes, targetTotalFiles: 5000, Policy);

        r.DeleteCount.Should().Be(0);
        r.Level.Should().Be(SafetyLevel.Ok);
    }

    // ---------- glob ----------

    [Theory]
    [InlineData("*.sln", "MyApp.sln", true)]
    [InlineData("*.sln", "MyApp.csproj", false)]
    [InlineData("package.json", "package.json", true)]
    [InlineData("package.json", "PACKAGE.JSON", true)]     // 大小写不敏感
    [InlineData(".env.*", ".env.local", true)]
    [InlineData(".env.*", ".environment", false)]
    public void MatchesGlob_Works(string pattern, string name, bool expected) =>
        DeleteGuard.MatchesGlob(pattern, name).Should().Be(expected);
}

public class SensitiveGuardTests
{
    [Fact]
    public void FindHits_DetectsDefaultPatterns()
    {
        var paths = new[]
        {
            "src/index.ts", ".env", "config/.env.production",
            "certs/server.pem", "keys/id_rsa", "README.md",
        };

        var hits = SensitiveGuard.FindHits(paths);

        hits.Should().BeEquivalentTo([".env", "config/.env.production", "certs/server.pem", "keys/id_rsa"]);
    }

    [Fact]
    public void FindHits_RespectsAllowlist()
    {
        var paths = new[] { ".env", ".env.example" };
        var hits = SensitiveGuard.FindHits(paths, allowlist: [".env.example"]);

        hits.Should().ContainSingle().Which.Should().Be(".env");
    }

    [Fact]
    public void FindHits_MatchesFileNameNotDirectory()
    {
        // 目录名叫 keys 不应命中，只看文件名
        var hits = SensitiveGuard.FindHits(["keys/readme.txt"]);
        hits.Should().BeEmpty();
    }

    [Fact]
    public void FindHits_CustomPatternsOverrideDefaults()
    {
        var hits = SensitiveGuard.FindHits([".env", "secret.txt"], patterns: ["secret.*"]);
        hits.Should().ContainSingle().Which.Should().Be("secret.txt");
    }
}

public class MutagenBridgeArgsTests
{
    private static Workspace Ws() => new()
    {
        Name = "demo",
        SshHost = "example-host",
        LocalPath = @"D:\code\demo",
        RemotePath = "/opt/ws/demo",
    };

    [Fact]
    public void BuildCreateArgs_RealtimeUsesTwoWaySafeAndPortable()
    {
        var args = MutagenBridge.BuildCreateArgs(Ws(), WorkMode.Realtime);

        args.Should().ContainInOrder("--mode", "two-way-safe");
        args.Should().ContainInOrder("--watch-mode", "portable");
    }

    [Fact]
    public void BuildCreateArgs_ManualUsesNoWatch()
    {
        var args = MutagenBridge.BuildCreateArgs(Ws(), WorkMode.Manual);

        args.Should().ContainInOrder("--mode", "two-way-safe");
        args.Should().ContainInOrder("--watch-mode", "no-watch");
    }

    [Fact]
    public void BuildCreateArgs_MirrorUsesOneWayReplica()
    {
        var args = MutagenBridge.BuildCreateArgs(Ws(), WorkMode.Mirror);

        args.Should().ContainInOrder("--mode", "one-way-replica");
        args.Should().ContainInOrder("--watch-mode", "no-watch");
    }

    [Fact]
    public void BuildCreateArgs_AlwaysIncludesBuiltInExcludes()
    {
        var args = MutagenBridge.BuildCreateArgs(Ws(), WorkMode.Realtime);

        // 回收站与临时目录必须排除，否则会被双向同步导致无限膨胀
        args.Should().Contain(".serversync-trash");
        args.Should().Contain(".serversync-tmp-*");
        args.Should().Contain(".serversync-manifest.jsonl");
    }

    [Fact]
    public void BuildCreateArgs_EndpointsAreAlphaLocalBetaRemote()
    {
        var args = MutagenBridge.BuildCreateArgs(Ws(), WorkMode.Realtime);

        // 最后两个参数：alpha=本地，beta=远端
        args[^2].Should().Be(@"D:\code\demo");
        args[^1].Should().Be("example-host:/opt/ws/demo");
    }

    [Fact]
    public void BuildCreateArgs_IncludesWorkspaceLabel()
    {
        var ws = Ws();
        var args = MutagenBridge.BuildCreateArgs(ws, WorkMode.Realtime);

        args.Should().ContainInOrder("--label", $"serversync-workspace={ws.Id}");
    }

    [Fact]
    public void BuildCreateArgs_DeduplicatesExcludeRules()
    {
        var ws = Ws();
        ws.ExcludeRules = ["node_modules", "node_modules", ".serversync-trash"];

        var args = MutagenBridge.BuildCreateArgs(ws, WorkMode.Realtime);

        args.Count(a => a == "node_modules").Should().Be(1);
        args.Count(a => a == ".serversync-trash").Should().Be(1);
    }

    [Fact]
    public void BuildCreateArgs_ExcludesGitMetadataFromWorktreeSync()
    {
        var ws = Ws();
        ws.ExcludeRules = [".git", "node_modules", ".GIT/"];

        var args = MutagenBridge.BuildCreateArgs(ws, WorkMode.Realtime);

        args.Should().Contain(".git");
        args.Count(a => a.Equals(".git", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
        args.Should().Contain("node_modules");
    }

    [Fact]
    public void RemoteUrl_IncludesUserWhenSpecified()
    {
        var ws = Ws();
        ws.SshUser = "ubuntu";

        MutagenBridge.RemoteUrl(ws).Should().Be("ubuntu@example-host:/opt/ws/demo");
    }

    [Fact]
    public void SessionMatchesWorkspace_UsesBothEndpointPaths()
    {
        var ws = Ws();
        var session = new MutagenSession
        {
            Alpha = new MutagenEndpoint
            {
                Protocol = "local",
                Path = ws.LocalPath,
            },
            Beta = new MutagenEndpoint
            {
                Protocol = "ssh",
                Host = ws.SshHost,
                Path = ws.RemotePath,
            },
        };

        MutagenBridge.SessionMatchesWorkspace(session, ws).Should().BeTrue();

        session.Beta.Path = "/opt/ws/old-project";
        MutagenBridge.SessionMatchesWorkspace(session, ws).Should().BeFalse();
    }

    [Fact]
    public void SessionMatchesWorkspace_AllowsTrailingPathSeparators()
    {
        var ws = Ws();
        var session = new MutagenSession
        {
            Alpha = new MutagenEndpoint
            {
                Protocol = "local",
                Path = ws.LocalPath + "\\",
            },
            Beta = new MutagenEndpoint
            {
                Protocol = "ssh",
                Host = ws.SshHost,
                Path = ws.RemotePath + "/",
            },
        };

        MutagenBridge.SessionMatchesWorkspace(session, ws).Should().BeTrue();
    }

    [Fact]
    public void SessionMatchesWorkspace_RejectsDifferentModeOrIgnoreRules()
    {
        var ws = Ws();
        ws.ExcludeRules = ["node_modules"];
        var session = new MutagenSession
        {
            Mode = "two-way-safe",
            Watch = new MutagenWatchConfig { Mode = "portable" },
            Ignore = new MutagenIgnoreConfig
            {
                Paths = Workspace.BuildWorktreeExcludeRules(ws.ExcludeRules),
            },
            Alpha = new MutagenEndpoint
            {
                Protocol = "local",
                Path = ws.LocalPath,
            },
            Beta = new MutagenEndpoint
            {
                Protocol = "ssh",
                Host = ws.SshHost,
                Path = ws.RemotePath,
            },
        };

        MutagenBridge.SessionMatchesWorkspace(session, ws, WorkMode.Realtime).Should().BeTrue();
        MutagenBridge.SessionMatchesWorkspace(session, ws, WorkMode.Manual).Should().BeFalse();

        session.Ignore!.Paths!.Add(".git");
        MutagenBridge.SessionMatchesWorkspace(session, ws, WorkMode.Realtime).Should().BeFalse();
    }

    [Fact]
    public void SessionName_IsStableAndShort()
    {
        var ws = Ws();
        var name = MutagenBridge.SessionName(ws);

        name.Should().StartWith("serversync-");
        name.Should().HaveLength("serversync-".Length + 8);
        MutagenBridge.SessionName(ws).Should().Be(name);   // 稳定
    }

    [Fact]
    public void EffectiveTtmuxWorkspace_DefaultsToNamespacedName()
    {
        Ws().EffectiveTtmuxWorkspace.Should().Be("serversync/demo");

        var ws = Ws();
        ws.TtmuxWorkspace = "custom";
        ws.EffectiveTtmuxWorkspace.Should().Be("custom");
    }
}
