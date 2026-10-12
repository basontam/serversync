using System.Diagnostics;
using System.Text;
using FluentAssertions;
using ServerSync.Core.Bootstrap;
using Xunit;

namespace ServerSync.Tests;

public class BootstrapTransferTests
{
    private static ProcessStartInfo PowerShell(string script, bool input = false) => new()
    {
        FileName = "powershell.exe",
        Arguments = "-NoProfile -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
        WorkingDirectory = AppContext.BaseDirectory,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = input,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };

    [Fact]
    public async Task Pipe_DrainsBothErrorStreamsAndCopiesBinaryBytes()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var producer = PowerShell("[Console]::Error.Write(('源' * 50000)); " +
            "$b = New-Object byte[] 1048576; [Console]::OpenStandardOutput().Write($b, 0, $b.Length)");
        var consumer = PowerShell("[Console]::Error.Write(('目标' * 50000)); " +
            "[Console]::OpenStandardInput().CopyTo([IO.Stream]::Null)", input: true);
        var result = await BootstrapTransfer.RunPipeAsync(producer, consumer, null, CancellationToken.None);

        result.Bytes.Should().Be(1048576);
        result.ProducerExitCode.Should().Be(0);
        result.ConsumerExitCode.Should().Be(0);
        result.ProducerError.Should().NotBeEmpty();
        result.ConsumerError.Should().NotBeEmpty();
        result.PumpError.Should().BeNull();
    }

    [Fact]
    public async Task Pipe_PreservesConsumerFailureInsteadOfOnlyBrokenPipe()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var producer = PowerShell("$b = New-Object byte[] 1048576; while ($true) { " +
            "[Console]::OpenStandardOutput().Write($b, 0, $b.Length) }");
        var consumer = PowerShell("[Console]::Error.Write('解压权限不足'); exit 7", input: true);
        var result = await BootstrapTransfer.RunPipeAsync(producer, consumer, null, CancellationToken.None);

        result.ConsumerExitCode.Should().Be(7);
        result.ConsumerError.Should().Contain("解压权限不足");
        result.PumpError.Should().NotBeNull();
    }

    [Fact]
    public async Task Pipe_CanCancelWhileWaitingForFirstBytes()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var watch = Stopwatch.StartNew();
        var act = () => BootstrapTransfer.RunPipeAsync(PowerShell("Start-Sleep 60"),
            PowerShell("[Console]::OpenStandardInput().CopyTo([IO.Stream]::Null)", input: true), null, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Pipe_TimesOutIfSourceHasNoProgress()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var act = () => BootstrapTransfer.RunPipeAsync(PowerShell("Start-Sleep 60"),
            PowerShell("[Console]::OpenStandardInput().CopyTo([IO.Stream]::Null)", input: true), null,
            CancellationToken.None, TimeSpan.FromMilliseconds(500));

        (await act.Should().ThrowAsync<BootstrapException>()).Which.Code.Should().Be("TRANSFER_TIMEOUT");
    }

    [Fact]
    public async Task Download_RejectsTruncatedArchive()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var act = () => BootstrapTransfer.DownloadAsync(PowerShell(
            "[Console]::OpenStandardOutput().WriteByte(42)"), Stream.Null, 100, null, CancellationToken.None);

        (await act.Should().ThrowAsync<BootstrapException>()).Which.Code.Should().Be("DOWNLOAD_SIZE");
    }
}
