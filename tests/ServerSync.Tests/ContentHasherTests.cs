using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using ServerSync.Core.Scanning;
using Xunit;

namespace ServerSync.Tests;

public class ContentHasherTests
{
    [Fact]
    public void Compute_TreatsCrLfAndLfAsTheSameTextContent()
    {
        using var crlf = new MemoryStream(Encoding.UTF8.GetBytes("first\r\nsecond\r\n"));
        using var lf = new MemoryStream(Encoding.UTF8.GetBytes("first\nsecond\n"));

        ContentHasher.Compute(crlf, "src/example.ts")
            .Should().Equal(ContentHasher.Compute(lf, "src/example.ts"));
    }

    [Fact]
    public void Compute_PreservesLoneCarriageReturn()
    {
        using var withCr = new MemoryStream(Encoding.UTF8.GetBytes("first\rsecond"));
        using var withLf = new MemoryStream(Encoding.UTF8.GetBytes("first\nsecond"));

        ContentHasher.Compute(withCr, "notes.txt")
            .Should().NotEqual(ContentHasher.Compute(withLf, "notes.txt"));
    }

    [Fact]
    public void Compute_DoesNotNormalizeBinaryExtensions()
    {
        var bytes = Encoding.UTF8.GetBytes("first\r\nsecond\r\n");
        using var stream = new MemoryStream(bytes);

        ContentHasher.Compute(stream, "assets/archive.bin")
            .Should().Equal(SHA256.HashData(bytes));
    }

    [Theory]
    [InlineData(".gitattributes", true)]
    [InlineData("src/app.ts", true)]
    [InlineData("package-lock.json", true)]
    [InlineData("resources/icon-20.png", false)]
    [InlineData("artifacts/release.zip", false)]
    [InlineData(".git/index", false)]
    [InlineData(".git/logs/HEAD", true)]
    public void ShouldNormalizeLineEndings_UsesSafeTextClassification(
        string path,
        bool expected)
    {
        ContentHasher.ShouldNormalizeLineEndings(path).Should().Be(expected);
    }
}
