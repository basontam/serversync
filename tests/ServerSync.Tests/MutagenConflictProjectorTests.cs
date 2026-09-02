using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Mutagen;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public sealed class MutagenConflictProjectorTests
{
    private const long T0 = 1_788_000_000_000;

    private static Entry F(string path, long size = 10) =>
        new(path, IsDir: false, Size: size, MtimeMs: T0);

    private static Dictionary<string, Entry> Map(params Entry[] entries) =>
        entries.ToDictionary(entry => entry.Path, entry => entry, StringComparer.Ordinal);

    [Fact]
    public void ExistingEngineConflictReplacesGuessedChange()
    {
        var plan = new SyncPlan
        {
            Changes =
            [
                new FileChange(
                    ChangeKind.Modify,
                    ChangeFlow.RemoteToLocal,
                    "build.sh",
                    IsDir: false,
                    SourceBytes: 20,
                    TargetBytes: 10),
            ],
        };
        var engineConflict = new MutagenConflict
        {
            Root = "build.sh",
            AlphaChanges =
            [
                new MutagenChange
                {
                    Path = "build.sh",
                    New = new MutagenFileEntry { Kind = "file", Size = 10 },
                },
            ],
            BetaChanges =
            [
                new MutagenChange
                {
                    Path = "build.sh",
                    New = new MutagenFileEntry { Kind = "file", Size = 20 },
                },
            ],
        };

        var result = MutagenConflictProjector.MergeIntoPlan(
            plan,
            [engineConflict],
            Map(F("build.sh", 10)),
            Map(F("build.sh", 20)));

        result.Changes.Should().BeEmpty();
        result.Conflicts.Should().ContainSingle();
        result.Conflicts[0].Path.Should().Be("build.sh");
        result.Conflicts[0].Kind.Should().Be(ConflictKind.BothModified);
        result.Conflicts[0].Local!.Size.Should().Be(10);
        result.Conflicts[0].Remote!.Size.Should().Be(20);
        result.Id.Should().Be(plan.Id);
    }

    [Fact]
    public void ExistingEngineConflictUsesLatestMtimeAndResetsTarget()
    {
        var plan = new SyncPlan
        {
            Changes =
            [
                new FileChange(
                    ChangeKind.Modify,
                    ChangeFlow.RemoteToLocal,
                    "build.sh",
                    IsDir: false,
                    SourceBytes: 20,
                    TargetBytes: 10),
            ],
        };
        var engineConflict = new MutagenConflict { Root = "build.sh" };

        var result = MutagenConflictProjector.MergeIntoPlan(
            plan,
            [engineConflict],
            Map(F("build.sh", 10) with { MtimeMs = T0 }),
            Map(F("build.sh", 20) with { MtimeMs = T0 + 60_000 }));

        result.Conflicts.Should().BeEmpty();
        result.Changes.Should().ContainSingle();
        result.Changes[0].Flow.Should().Be(ChangeFlow.RemoteToLocal);
        result.Changes[0].RequiresTargetReset.Should().BeTrue();
    }

    [Fact]
    public void DirectoryConflictCoversNestedGuessedChanges()
    {
        var plan = new SyncPlan
        {
            Changes =
            [
                new FileChange(
                    ChangeKind.Modify,
                    ChangeFlow.RemoteToLocal,
                    "deck/build.sh",
                    IsDir: false),
                new FileChange(
                    ChangeKind.Modify,
                    ChangeFlow.LocalToRemote,
                    "other.txt",
                    IsDir: false),
            ],
        };

        var result = MutagenConflictProjector.MergeIntoPlan(
            plan,
            [new MutagenConflict
            {
                Root = "deck",
                AlphaChanges =
                [
                    new MutagenChange
                    {
                        Path = "deck/build.sh",
                        New = new MutagenFileEntry { Kind = "file", Size = 10 },
                    },
                ],
                BetaChanges =
                [
                    new MutagenChange
                    {
                        Path = "deck/build.sh",
                        New = new MutagenFileEntry { Kind = "file", Size = 12 },
                    },
                ],
            }],
            Map(),
            Map());

        result.Changes.Should().ContainSingle();
        result.Changes[0].Path.Should().Be("other.txt");
        result.Conflicts.Should().ContainSingle();
        result.Conflicts[0].Path.Should().Be("deck");
        result.Conflicts[0].Local!.IsDir.Should().BeTrue();
        result.Conflicts[0].Remote!.IsDir.Should().BeTrue();
    }
}
