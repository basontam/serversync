using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public class ContentHashCoordinatorTests
{
    private const long T0 = 1_788_000_000_000;

    private static Entry F(string path, long size = 10, long mtime = T0) =>
        new(path, IsDir: false, Size: size, MtimeMs: mtime);

    [Fact]
    public void SelectPaths_WithoutBaseline_SelectsSamePathFilesIncludingSizeDifferences()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["same.txt"] = F("same.txt"),
            ["different-size.txt"] = F("different-size.txt", 10),
            ["local-only.txt"] = F("local-only.txt"),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["same.txt"] = F("same.txt", mtime: T0 + 60_000),
            ["different-size.txt"] = F("different-size.txt", 11),
            ["remote-only.txt"] = F("remote-only.txt"),
        };

        var paths = ContentHashCoordinator.SelectPaths(
            new Dictionary<string, Entry>(StringComparer.Ordinal),
            local,
            remote,
            new SyncOptions());

        paths.Should().Equal("different-size.txt", "same.txt");
    }

    [Fact]
    public void SelectPaths_WithBaseline_OnlySelectsMetadataCandidates()
    {
        var baseline = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["unchanged.txt"] = F("unchanged.txt") with { Hash = [1, 2, 3] },
            ["changed.txt"] = F("changed.txt", mtime: T0),
        };
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["unchanged.txt"] = F("unchanged.txt"),
            ["changed.txt"] = F("changed.txt", mtime: T0 + 60_000),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["unchanged.txt"] = F("unchanged.txt"),
            ["changed.txt"] = F("changed.txt", mtime: T0 + 60_000),
        };

        var paths = ContentHashCoordinator.SelectPaths(
            baseline, local, remote, new SyncOptions());

        paths.Should().Equal("changed.txt");
    }

    [Fact]
    public void SelectPaths_WithMetadataOnlyBaseline_RequiresContentHash()
    {
        var baseline = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt"),
        };
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt"),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt"),
        };

        ContentHashCoordinator.SelectPaths(baseline, local, remote, new SyncOptions())
            .Should().Equal("a.txt");
    }

    [Fact]
    public void ReuseBaselineHashes_DoesNotReadUnchangedFileAgain()
    {
        var baseline = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt") with { Hash = [1, 2, 3] },
        };
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt"),
        };

        ContentHashCoordinator.ReuseBaselineHashes(baseline, entries);

        entries["a.txt"].Hash.Should().Equal([1, 2, 3]);
    }

    [Fact]
    public void SelectPaths_SizeAndTimePolicyDoesNotReadContents()
    {
        var options = new SyncOptions { Checksum = ChecksumPolicy.SizeAndTime };
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt"),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt", mtime: T0 + 60_000),
        };

        ContentHashCoordinator.SelectPaths(
                new Dictionary<string, Entry>(StringComparer.Ordinal),
                local,
                remote,
                options)
            .Should().BeEmpty();
    }

    [Fact]
    public void SelectPaths_SkipsFilesWithEndpointFingerprintHashes()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt", mtime: T0) with { Hash = [1, 2, 3] },
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = F("a.txt", mtime: T0 + 60_000) with { Hash = [1, 2, 3] },
        };

        ContentHashCoordinator.SelectPaths(
                new Dictionary<string, Entry>(StringComparer.Ordinal),
                local,
                remote,
                new SyncOptions())
            .Should().BeEmpty();
    }
}
