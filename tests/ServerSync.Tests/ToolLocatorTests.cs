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
}
