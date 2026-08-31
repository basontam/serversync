using FluentAssertions;
using ServerSync.Core.Services;
using Xunit;

namespace ServerSync.Tests;

public class RemoteRootProbeTests
{
    [Theory]
    [InlineData("/home/ubuntu\n", "/home/ubuntu")]
    [InlineData("/home/ubuntu\r\n", "/home/ubuntu")]
    [InlineData("/\n", "/")]
    [InlineData("登录提示\n/home/dev\n", "/home/dev")]
    public void ParseRoot_ReturnsLastAbsolutePath(string output, string expected)
    {
        RemoteRootProbe.ParseRoot(output).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/path\n")]
    [InlineData("HOME=/home/dev\n")]
    public void ParseRoot_RejectsInvalidOutput(string output)
    {
        Action action = () => RemoteRootProbe.ParseRoot(output);

        action.Should().Throw<FormatException>();
    }

    [Fact]
    public void BuildProbeCommand_OnlyUsesHomeAndPwd()
    {
        var command = RemoteRootProbe.BuildProbeCommand();

        command.Should().Contain("${HOME:-}");
        command.Should().Contain("pwd -P");
        command.ToLowerInvariant().Should().NotContain("claude");
        command.Should().NotContain("/srv/example-runtime");
    }
}
