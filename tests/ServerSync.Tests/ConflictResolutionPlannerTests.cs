using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public class ConflictResolutionPlannerTests
{
    private static Entry F(string path, long size = 10, long mtime = 1_788_000_000_000) =>
        new(path, IsDir: false, Size: size, MtimeMs: mtime);

    [Fact]
    public void KeepLocal_ResetsRemoteBeforeOverwrite()
    {
        var change = ConflictResolutionPlanner.BuildChanges(
            [new ConflictItem
            {
                Path = "a.txt",
                Kind = ConflictKind.BothModified,
                Local = F("a.txt", 20),
                Remote = F("a.txt", 30),
                Resolution = ConflictResolution.KeepLocal,
            }])[0];

        change.Flow.Should().Be(ChangeFlow.LocalToRemote);
        change.Kind.Should().Be(ChangeKind.Modify);
        change.RequiresTargetReset.Should().BeTrue();
    }

    [Fact]
    public void KeepRemote_WhenRemoteDeleted_DeletesLocal()
    {
        var change = ConflictResolutionPlanner.BuildChanges(
            [new ConflictItem
            {
                Path = "a.txt",
                Kind = ConflictKind.DeletedVsModified,
                Local = F("a.txt", 30),
                Remote = null,
                Resolution = ConflictResolution.KeepRemote,
            }])[0];

        change.Flow.Should().Be(ChangeFlow.RemoteToLocal);
        change.Kind.Should().Be(ChangeKind.Delete);
    }

    [Fact]
    public void UnresolvedAndUnsupportedChoicesDoNotProduceActions()
    {
        var conflicts = new[]
        {
            new ConflictItem
            {
                Path = "a.txt",
                Kind = ConflictKind.BothAdded,
                Local = F("a.txt"),
                Remote = F("a.txt"),
                Resolution = ConflictResolution.Unresolved,
            },
            new ConflictItem
            {
                Path = "b.txt",
                Kind = ConflictKind.BothAdded,
                Local = F("b.txt"),
                Remote = F("b.txt"),
                Resolution = ConflictResolution.KeepBoth,
            },
        };

        ConflictResolutionPlanner.BuildChanges(conflicts).Should().BeEmpty();
        ConflictResolutionPlanner.IsExecutable(ConflictResolution.Skip).Should().BeFalse();
    }
}
