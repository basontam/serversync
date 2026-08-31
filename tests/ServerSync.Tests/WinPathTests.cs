using System.Text;
using FluentAssertions;
using ServerSync.Core.Platform;
using Xunit;

namespace ServerSync.Tests;

/// <summary>对应规格 §1.4 的单测用例清单。</summary>
public class WinPathTests
{
    // ---------- ToRelative ----------

    [Theory]
    [InlineData(@"D:\code", @"D:\code\a.txt", "a.txt")]
    [InlineData(@"D:\code\", @"D:\code\src\a.txt", "src/a.txt")]      // 容忍 root 尾部斜杠
    [InlineData(@"D:\code", @"D:\code\src\my project\a.txt", "src/my project/a.txt")]
    [InlineData(@"D:\code", @"D:\code", "")]
    public void ToRelative_Works(string root, string full, string expected) =>
        WinPath.ToRelative(root, full).Should().Be(expected);

    [Fact]
    public void ToRelative_OutsideRoot_Throws() =>
        FluentActions.Invoking(() => WinPath.ToRelative(@"D:\code", @"D:\other\a.txt"))
            .Should().Throw<ArgumentException>();

    [Fact]
    public void ToRelative_IsCaseInsensitiveOnRoot() =>
        WinPath.ToRelative(@"d:\CODE", @"D:\code\a.txt").Should().Be("a.txt");

    // ---------- ToRemote ----------

    [Theory]
    [InlineData("/opt/ws", "src/a.txt", "/opt/ws/src/a.txt")]
    [InlineData("/opt/ws/", "src/a.txt", "/opt/ws/src/a.txt")]        // 不产生双斜杠
    [InlineData("/opt/ws", "", "/opt/ws")]
    public void ToRemote_Works(string root, string rel, string expected) =>
        WinPath.ToRemote(root, rel).Should().Be(expected);

    // ---------- ToLocal ----------

    [Theory]
    [InlineData(@"D:\code", "src/my project/a.txt", @"D:\code\src\my project\a.txt")]
    [InlineData(@"D:\code\", "a.txt", @"D:\code\a.txt")]
    public void ToLocal_Works(string root, string rel, string expected) =>
        WinPath.ToLocal(root, rel).Should().Be(expected);

    // ---------- ToMsys ----------

    [Theory]
    [InlineData(@"C:\foo\bar", "/c/foo/bar")]
    [InlineData(@"c:\FOO\Bar", "/c/FOO/Bar")]        // 仅盘符小写，其余保留大小写
    [InlineData(@"\\srv\share\x", "//srv/share/x")]  // UNC
    [InlineData("/c/already", "/c/already")]         // 已是 MSYS 风格
    [InlineData(@"D:\", "/d")]
    public void ToMsys_Works(string input, string expected) =>
        WinPath.ToMsys(input).Should().Be(expected);

    // ---------- ToExtended ----------

    [Theory]
    [InlineData(@"D:\code\a.txt", @"\\?\D:\code\a.txt")]
    [InlineData(@"\\?\D:\code", @"\\?\D:\code")]     // 已含前缀，原样返回
    [InlineData(@"\\srv\share", @"\\?\UNC\srv\share")]
    public void ToExtended_Works(string input, string expected) =>
        WinPath.ToExtended(input).Should().Be(expected);

    // ---------- Normalize / 防目录穿越 ----------

    [Theory]
    [InlineData("a/b/../../c.txt", "c.txt")]
    [InlineData("./a/./b.txt", "a/b.txt")]
    [InlineData("../../etc/passwd", "etc/passwd")]   // 穿越被吃掉，不会逃出根
    [InlineData("a//b///c.txt", "a/b/c.txt")]
    [InlineData(@"a\b\c.txt", "a/b/c.txt")]
    public void Normalize_PreventsTraversal(string input, string expected) =>
        WinPath.Normalize(input).Should().Be(expected);

    [Fact]
    public void Normalize_ConvertsNfdToNfc()
    {
        // macOS 用 NFD："é" = e + U+0301
        var nfd = "src/caf\u0065\u0301.txt";
        var nfc = "src/caf\u00e9.txt";

        nfd.Should().NotBe(nfc);                       // 原始字节不同
        WinPath.Normalize(nfd).Should().Be(WinPath.Normalize(nfc));
        WinPath.Normalize(nfd).IsNormalized(NormalizationForm.FormC).Should().BeTrue();
    }

    [Fact]
    public void Normalize_HandlesChinesePath() =>
        WinPath.Normalize(@"src\中文目录\文件.txt").Should().Be("src/中文目录/文件.txt");

    // ---------- Validate ----------

    [Theory]
    [InlineData("src/CON")]
    [InlineData("src/con.txt")]      // 去扩展名后匹配
    [InlineData("PRN")]
    [InlineData("src/COM1.log")]
    public void Validate_DetectsReservedNames(string path) =>
        WinPath.Validate(path).Should().Be(PathIssue.ReservedName);

    [Theory]
    [InlineData("src/a<b.txt")]
    [InlineData("src/a|b.txt")]
    [InlineData("src/a?.txt")]
    [InlineData("src/a\"b.txt")]
    public void Validate_DetectsInvalidChars(string path) =>
        WinPath.Validate(path).Should().Be(PathIssue.InvalidChar);

    [Theory]
    [InlineData("src/a.")]
    [InlineData("src/a ")]
    [InlineData("dir /file.txt")]
    public void Validate_DetectsTrailingSpaceOrDot(string path) =>
        WinPath.Validate(path).Should().Be(PathIssue.TrailingSpace);

    [Fact]
    public void Validate_DetectsTooLong()
    {
        var longPath = string.Join('/', Enumerable.Repeat("abcdefghij", 30));
        WinPath.Validate(longPath, @"D:\code", longPathsEnabled: false)
            .Should().Be(PathIssue.TooLong);
    }

    [Fact]
    public void Validate_SkipsLengthCheckWhenLongPathsEnabled()
    {
        var longPath = string.Join('/', Enumerable.Repeat("abcdefghij", 30));
        WinPath.Validate(longPath, @"D:\code", longPathsEnabled: true)
            .Should().BeNull();
    }

    [Theory]
    [InlineData("src/index.tsx")]
    [InlineData("src/中文/文件.txt")]
    [InlineData("dir with space/a.txt")]
    [InlineData(".env.example")]      // 点开头合法
    public void Validate_AcceptsValidPaths(string path) =>
        WinPath.Validate(path).Should().BeNull();

    [Fact]
    public void Validate_EmptyPathIsOk() =>
        WinPath.Validate("").Should().BeNull();
}
