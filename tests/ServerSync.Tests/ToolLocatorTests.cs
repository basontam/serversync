using FluentAssertions;
using ServerSync.Core.Platform;
using Xunit;

namespace ServerSync.Tests;

public sealed class ToolLocatorTests
{
    [Fact]
    public void ResolveConfiguredTtmuxPath_AcceptsExecutableFile()
    {
        var root = CreateTempDirectory();
        try
        {
            var executable = Path.Combine(root, "ttmux.exe");
            File.WriteAllText(executable, string.Empty);

            var expected = Path.GetFullPath(executable);
            ToolLocator.ResolveConfiguredTtmuxPath(executable)
                .Should().Be(expected);
            ToolLocator.FindTtmux(executable).Should().Be(expected);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolveConfiguredTtmuxPath_AcceptsDirectoryContainingExecutable()
    {
        var root = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "ttmux.exe"), string.Empty);

            ToolLocator.ResolveConfiguredTtmuxPath(root)
                .Should().Be(Path.Combine(Path.GetFullPath(root), "ttmux.exe"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C:\\does-not-exist\\ttmux.exe")]
    public void ResolveConfiguredTtmuxPath_ReturnsNullForBlankOrMissingPath(string? path) =>
        ToolLocator.ResolveConfiguredTtmuxPath(path).Should().BeNull();

    private static string CreateTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ssttmux-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    [Theory]
    [InlineData(true, true, true, "configured")]
    [InlineData(false, true, true, "beside")]
    [InlineData(false, false, true, "unpacked")]
    [InlineData(false, false, false, "installed")]
    public void FindTtmux_PrefersConfiguredThenPortableBeforeInstalled(
        bool configuredExists, bool besideExists, bool unpackedExists, string expected)
    {
        var root = Directory.CreateTempSubdirectory("ssttmux-");
        try
        {
            var app = root.CreateSubdirectory("Portable tools");
            var candidates = new Dictionary<string, string>
            {
                ["configured"] = Path.Combine(root.FullName, "ttmux.exe"),
                ["beside"] = Path.Combine(app.FullName, "ttmux.exe"),
                ["unpacked"] = Path.Combine(app.CreateSubdirectory("ttmux-win32-x64").FullName, "ttmux.exe"),
                ["installed"] = Path.Combine(root.FullName, "installed", "ttmux.exe"),
            };
            if (configuredExists) { File.WriteAllText(candidates["configured"], ""); }
            if (besideExists) { File.WriteAllText(candidates["beside"], ""); }
            if (unpackedExists) { File.WriteAllText(candidates["unpacked"], ""); }

            var fallbackCalls = 0;
            var actual = ToolLocator.FindTtmux(candidates["configured"], app.FullName, () =>
            {
                fallbackCalls++;
                return candidates["installed"];
            });

            actual.Should().Be(candidates[expected]);
            fallbackCalls.Should().Be(expected == "installed" ? 1 : 0);
        }
        finally { root.Delete(recursive: true); }
    }
}
