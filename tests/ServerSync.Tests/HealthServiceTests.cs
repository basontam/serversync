using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;
using Xunit;

namespace ServerSync.Tests;

/// <summary>
/// 语义逐字对齐原版 claudeAuthSummary（MenuBarView.swift L306-324）：
///   含 "loggedIn": true  → JSON 解析 subscriptionType（非空则 capitalized 括注）
///   含 "loggedIn": false → "Not logged in"
///   其他               → "Unavailable"
/// </summary>
public class HealthServiceTests
{
    [Fact]
    public void PendingPaths_DoNotCheckOrCreateThePreviousSessionsDirectory()
    {
        var ws = new Workspace { Name = "example", SshHost = "host", LocalPath = "local", RemotePath = "/previous" };
        var confirmedKey = SavedConnectionCheck.EndpointKey(ws);
        ws.ConfirmClaudeBinding("new-session");
        HealthService.DirectoryToCheck(ws).Should().BeNull();
        var pendingKey = SavedConnectionCheck.EndpointKey(ws);
        pendingKey.Should().NotBe(confirmedKey);
        var ensure = () => RemoteDirectoryBrowser.BuildEnsurePathCommand(ws);
        ensure.Should().Throw<InvalidOperationException>();
        ws.RemotePath = "/another-previous-path";
        SavedConnectionCheck.EndpointKey(ws).Should().Be(pendingKey);
        ws.SessionPathsPending = false;
        ws.RemotePath = "";
        SavedConnectionCheck.EndpointKey(ws).Should().Be(pendingKey);
        ws.RemotePath = "/";
        SavedConnectionCheck.EndpointKey(ws).Should().NotBe(pendingKey);
    }

    [Theory]
    [InlineData("~", "mkdir -p \"$HOME\"")]
    [InlineData("~/New Project", "mkdir -p \"$HOME/\"'New Project'")]
    public void EnsurePath_ResolvesHomeRelativePaths(string path, string expected)
    {
        var ws = new Workspace { Name = "example", SshHost = "host", LocalPath = "", RemotePath = path };
        RemoteDirectoryBrowser.BuildEnsurePathCommand(ws).Should().Be(expected);
    }

    [Fact]
    public void ConnectionCheckKey_TracksConnectionTargetNotSessionOrLocalPath()
    {
        var ws = new Workspace { Name = "测试", SshHost = "server", LocalPath = "local", RemotePath = "/project" };
        var key = SavedConnectionCheck.EndpointKey(ws);
        ws.LocalPath = "other-local";
        ws.ClaudeSessionId = "other-session";
        ws.RemoteSessionId = "other-tmux";
        SavedConnectionCheck.EndpointKey(ws).Should().Be(key);
        ws.RemotePath = "/other-project";
        SavedConnectionCheck.EndpointKey(ws).Should().NotBe(key);
        ws.RemotePath = "/project";
        ws.SshHost = "other-server";
        SavedConnectionCheck.EndpointKey(ws).Should().NotBe(key);
    }

    // ---------- ClaudeAuthSummary：对齐原版三态 ----------

    [Fact]
    public void MountedClaudeProfile_HealthAndHistoryUseTheSameReadOnlyDirectory()
    {
        var ws = new Workspace { Name = "container", SshHost = "host", LocalPath = "", RemotePath = "/srv/workspace",
            ClaudeCommand = "claudeuk", RemoteClaudeConfigDir = "/srv/Claude user's home/.claude" };
        var key = SavedConnectionCheck.EndpointKey(ws);
        var auth = HealthService.BuildClaudeAuthCommand(ws);
        var history = ServerSync.Core.Terminal.ClaudeSessionService.BuildListCommand(ws);
        foreach (var command in new[] { auth, history })
        {
            command.Should().Contain(ServerSync.Core.Scanning.RemoteScanner.ShellQuote(ws.RemoteClaudeConfigDir));
            command.Should().NotContain("auth status").And.NotContain("sudo ").And.NotContain("exec claudeuk");
        }
        ws.RemoteClaudeConfigDir = null;
        SavedConnectionCheck.EndpointKey(ws).Should().NotBe(key);
        HealthService.BuildClaudeAuthCommand(ws).Should().NotContain("auth status");
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("refresh-needed", false)]
    [InlineData("expired", false)]
    [InlineData("unreadable", false)]
    [InlineData("unexpected", false)]
    public void OfflineStatus_OnlyAcceptsCurrentCredentials(string status, bool ok) =>
        HealthService.CachedOAuthStatus(status).Ok.Should().Be(ok);

    [Theory]
    [InlineData("{\"loggedIn\": true}")]
    [InlineData("{\"loggedIn\":true, \"subscriptionType\": \"\"}")]
    public void AuthSummary_LoggedInWithoutSubscription_ReturnsPlain(string output) =>
        HealthService.ClaudeAuthSummary(output).Should().Be("Logged in");

    [Fact]
    public void AuthSummary_LoggedInWithSubscription_Capitalizes()
    {
        // 原版 .capitalized：首字母大写
        HealthService.ClaudeAuthSummary(
            """{"loggedIn": true, "subscriptionType": "claudePro"}""")
            .Should().Be("Logged in (ClaudePro)");
    }

    [Fact]
    public void AuthSummary_LoggedInWithAlreadyCapitalizedSubscription_NoDoubleCap() =>
        HealthService.ClaudeAuthSummary(
            """{"loggedIn": true, "subscriptionType": "Max"}""")
            .Should().Be("Logged in (Max)");

    [Fact]
    public void AuthSummary_NotLoggedIn() =>
        HealthService.ClaudeAuthSummary("""{"loggedIn": false}""")
            .Should().Be("Not logged in");

    [Theory]
    [InlineData("")]
    [InlineData("some error output")]
    [InlineData("command not found")]
    public void AuthSummary_Unparseable_ReturnsUnavailable(string output) =>
        HealthService.ClaudeAuthSummary(output).Should().Be("Unavailable");

    /// <summary>
    /// 远端可能输出升级提示等前缀 —— 原版直接 JSONSerialization 整体解析会失败返回 "Logged in"；
    /// 本实现提取首个 JSON 块再解析（比原版更稳，语义一致）。
    /// </summary>
    [Fact]
    public void AuthSummary_PrefixBeforeJson_StillParsesSubscription() =>
        HealthService.ClaudeAuthSummary(
            "A new version is available. Run npm update.\n{\"loggedIn\": true, \"subscriptionType\": \"pro\"}")
            .Should().Be("Logged in (Pro)");

    [Fact]
    public void AuthSummary_MalformedJsonFallsBackToLoggedIn() =>
        // 提取到的 JSON 块解析失败 → 按原版兜底 "Logged in"
        HealthService.ClaudeAuthSummary("\"loggedIn\": true {broken")
            .Should().Be("Logged in");

    [Fact]
    public void AuthCommand_PrefersContainerWrapperWhenAvailable()
    {
        var ws = new Workspace
        {
            Name = "managed-example",
            SshHost = "managed-example",
            LocalPath = "C:\\workspace\\managed-example",
            RemotePath = "/srv/example/managed-example",
        };

        var command = HealthService.BuildClaudeAuthCommand(ws);

        command.Should().Contain("sudo -n /usr/local/bin/run-managed-claude");
        command.Should().Contain("'claude' auth status");
        command.Should().Contain("else 'claude' auth status; fi");
    }

    [Fact]
    public void AuthCommand_ManagedHostManagedLauncherUsesTheSameContainerWrapper()
    {
        var ws = new Workspace
        {
            Name = "managed-example",
            SshHost = "managed-example",
            LocalPath = "C:\\workspace\\managed-example",
            RemotePath = "/srv/example/claude",
            ClaudeCommand = "claude-managed",
        };

        var command = HealthService.BuildClaudeAuthCommand(ws);

        command.Should().Contain("/usr/local/bin/claude-managed");
        command.Should().Contain("sudo -n /usr/local/bin/run-managed-claude claude auth status");
        command.Should().NotContain("run-managed-claude 'claude-managed'");
    }

    [Fact]
    public void EnsurePathCommand_UsesEffectiveClaudePath()
    {
        var ws = new Workspace
        {
            Name = "managed-example",
            SshHost = "managed-example",
            LocalPath = "C:\\workspace\\managed-example",
            RemotePath = "/srv/example/managed-example",
        };

        RemoteDirectoryBrowser.BuildEnsurePathCommand(ws)
            .Should().Be("mkdir -p '/srv/example/managed-example'");
    }

    // ---------- ExtractFirstJson ----------

    [Theory]
    [InlineData("{}", "{}")]
    [InlineData("prefix {\"a\":1} suffix", "{\"a\":1}")]
    [InlineData("{\"a\":{\"b\":2}}", "{\"a\":{\"b\":2}}")]        // 嵌套配平
    [InlineData("{a} {b}", "{a}")]                                  // 取首个
    public void ExtractFirstJson_Works(string text, string expected) =>
        HealthService.ExtractFirstJson(text).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData("no braces")]
    [InlineData("{unclosed")]
    public void ExtractFirstJson_NoJson_ReturnsNull(string text) =>
        HealthService.ExtractFirstJson(text).Should().BeNull();

    // ---------- HealthCheckItem 展示属性 ----------

    [Fact]
    public void HealthItem_SymbolAndBrush()
    {
        var ok = new HealthCheckItem("SSH", true, "detail");
        var bad = new HealthCheckItem("SSH", false, "detail");

        ok.Symbol.Should().Be("●");
        ok.Brush.Should().Be("#1D9E75");
        bad.Symbol.Should().Be("○");
        bad.Brush.Should().Be("#B4B2A9");
    }

    // ---------- WorkspaceHealth Label（对齐原版 ConnectionHealth.label） ----------

    [Theory]
    [InlineData(ConnectionHealth.Healthy, "就绪")]
    [InlineData(ConnectionHealth.Warning, "需关注")]
    [InlineData(ConnectionHealth.Unavailable, "不可用")]
    [InlineData(ConnectionHealth.Unknown, "未检查")]
    public void HealthLabel_Maps(ConnectionHealth health, string expected) =>
        new WorkspaceHealth(true, true, "", "", health, []).Label.Should().Be(expected);
}
