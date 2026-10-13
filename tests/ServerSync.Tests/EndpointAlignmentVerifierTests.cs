using FluentAssertions;
using ServerSync.Core.Models;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public class EndpointAlignmentVerifierTests
{
    [Theory]
    [InlineData(ChangeKind.Add)]
    [InlineData(ChangeKind.Modify)]
    public void ExpectedTransfers_BothEndpointsMissingMustFail(ChangeKind kind)
    {
        var check = () => EndpointAlignmentVerifier.EnsureExpectedTransfersExist(
            [new FileChange(kind, ChangeFlow.RemoteToLocal, "asset.page", false)],
            new Dictionary<string, Entry>(), new Dictionary<string, Entry>());
        check.Should().Throw<IOException>().WithMessage("*asset.page*");
    }

    [Fact]
    public void ExpectedTransfers_ExistingFilesPass()
    {
        var entries = new Dictionary<string, Entry> { ["asset.page"] = FileEntry("asset.page") };
        var check = () => EndpointAlignmentVerifier.EnsureExpectedTransfersExist(
            [new FileChange(ChangeKind.Modify, ChangeFlow.RemoteToLocal, "asset.page", false)], entries, entries);
        check.Should().NotThrow();
    }

    private static Entry FileEntry(
        string path,
        long size = 10,
        long mtime = 1_788_000_000_000,
        byte[]? hash = null) =>
        new(path, false, size, mtime, Hash: hash);

    [Fact]
    public void Compare_IgnoresMtimeWhenContentMatches()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", mtime: 1_788_000_000_000, hash: [1, 2, 3]),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", mtime: 1_788_000_100_000, hash: [1, 2, 3]),
        };

        var result = EndpointAlignmentVerifier.Compare(local, remote, requireContentHash: true);

        result.IsAligned.Should().BeTrue();
    }

    [Fact]
    public void Compare_AllowsCanonicalHashAcrossLineEndingSizeDifference()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", size: 11, hash: [1, 2, 3]),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", size: 10, hash: [1, 2, 3]),
        };

        var result = EndpointAlignmentVerifier.Compare(local, remote, requireContentHash: true);

        result.IsAligned.Should().BeTrue();
        result.SizeMismatches.Should().BeEmpty();
    }

    [Fact]
    public void Compare_RequiresHashForContentVerification()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt"),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", mtime: 1_788_000_100_000),
        };

        var result = EndpointAlignmentVerifier.Compare(local, remote, requireContentHash: true);

        result.IsAligned.Should().BeFalse();
        result.UnverifiedPaths.Should().ContainSingle("a.txt");
        result.SizeMismatches.Should().BeEmpty();
    }

    [Fact]
    public void Compare_DetectsContentMismatchEvenWhenSizeAndTimeMatch()
    {
        var local = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", hash: [1]),
        };
        var remote = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["a.txt"] = FileEntry("a.txt", hash: [2]),
        };

        var result = EndpointAlignmentVerifier.Compare(local, remote, requireContentHash: true);

        result.IsAligned.Should().BeFalse();
        result.ContentMismatches.Should().ContainSingle("a.txt");
    }

    [Fact]
    public void Describe_SeparatesMissingAndUnverifiedPaths()
    {
        var result = EndpointAlignmentVerifier.Compare(
            new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["local.txt"] = FileEntry("local.txt"),
            },
            new Dictionary<string, Entry>(StringComparer.Ordinal)
            {
                ["remote.txt"] = FileEntry("remote.txt"),
            },
            requireContentHash: true);

        result.Describe().Should().Contain("仅本地 1").And.Contain("仅远端 1");
    }
}
