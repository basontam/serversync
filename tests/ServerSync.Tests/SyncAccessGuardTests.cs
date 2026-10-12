using FluentAssertions;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public sealed class SyncAccessGuardTests
{
    [Fact]
    public void EngineAccessFailure_IncludesEndpointPathAndClosingAdvice()
    {
        var session = new MutagenSession
        {
            Alpha = new MutagenEndpoint { ScanProblems = [new MutagenProblem
            {
                Path = "model/~$示例模型_v4.xlsx", Error = "used by another process",
            }] },
            Beta = new MutagenEndpoint { TransitionProblems = [new MutagenProblem
            {
                Path = "report.md", Error = "permission denied",
            }] },
        };
        var check = () => SyncAccessGuard.ThrowIfEndpointProblems([session]);
        check.Should().Throw<IOException>()
            .WithMessage("*本地扫描：model/~$示例模型_v4.xlsx*used by another process*远端传输：report.md*permission denied*请保存并关闭相关文档*");
        session.Alpha.ScanProblems = null;
        session.Beta.TransitionProblems = null;
        check.Should().NotThrow();
    }

    [Fact]
    public void UnexpandedProblemsCannotBeReportedAsSuccess()
    {
        var check = () => SyncAccessGuard.ThrowIfEndpointProblems([new MutagenSession
        {
            Alpha = new MutagenEndpoint { ExcludedScanProblems = 1 },
        }]);
        check.Should().Throw<IOException>().WithMessage("*未展开的访问问题*");
    }
}
