using System.Diagnostics;
using System.Text;

namespace ServerSync.Core.Bootstrap;

/// <summary>首包二进制管道：持续排空错误流，异常或取消时结束子进程。</summary>
internal static class BootstrapTransfer
{
    internal sealed record PipeResult(int ProducerExitCode, string ProducerError,
        int ConsumerExitCode, string ConsumerError, long Bytes, IOException? PumpError);

    internal static ProcessStartInfo SshStartInfo(string ssh, string host, string command)
    {
        var info = new ProcessStartInfo(ssh)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-T", "-o", "BatchMode=yes", "-o", "Compression=no",
                     "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15",
                     "-o", "ServerAliveCountMax=3", host, command })
        {
            info.ArgumentList.Add(arg);
        }

        return info;
    }

    internal static async Task<PipeResult> RunPipeAsync(
        ProcessStartInfo producerInfo, ProcessStartInfo consumerInfo,
        IProgress<BootstrapProgress>? progress, CancellationToken ct,
        TimeSpan? idleTimeout = null)
    {
        using var producer = new Process { StartInfo = producerInfo };
        using var consumer = new Process { StartInfo = consumerInfo };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var registration = timeout.Token.Register(() => { Stop(producer); Stop(consumer); });
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            producer.Start();
            var producerError = producer.StandardError.ReadToEndAsync();
            consumer.Start();
            var consumerError = consumer.StandardError.ReadToEndAsync();
            var consumerOutput = consumer.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            IOException? pumpError = null;
            long bytes = 0;
            try
            {
                bytes = await CopyAsync(producer.StandardOutput.BaseStream,
                    consumer.StandardInput.BaseStream, 0, progress, timeout,
                    idleTimeout ?? TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                pumpError = ex;
                // 解压器提前退出时停止生产端，否则远端仍可能继续打包。
                Stop(producer);
            }
            finally
            {
                try { consumer.StandardInput.Close(); }
                catch (IOException) { }
            }

            await Task.WhenAll(producer.WaitForExitAsync(timeout.Token),
                consumer.WaitForExitAsync(timeout.Token), consumerOutput).ConfigureAwait(false);
            return new PipeResult(producer.ExitCode, await producerError.ConfigureAwait(false),
                consumer.ExitCode, await consumerError.ConfigureAwait(false), bytes, pumpError);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BootstrapException("TRANSFER_TIMEOUT", "首包传输连续两分钟没有进展，请检查网络、远端打包或本地磁盘");
        }
        finally
        {
            Stop(producer);
            Stop(consumer);
        }
    }

    internal static async Task<long> DownloadAsync(ProcessStartInfo info, Stream target,
        long totalSize, IProgress<BootstrapProgress>? progress, CancellationToken ct)
    {
        using var process = new Process { StartInfo = info };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var registration = timeout.Token.Register(() => Stop(process));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            process.Start();
            var error = process.StandardError.ReadToEndAsync();
            var bytes = await CopyAsync(process.StandardOutput.BaseStream, target, totalSize,
                progress, timeout, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var detail = (await error.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
            {
                throw new BootstrapException("DOWNLOAD", $"下载压缩包失败（exit={process.ExitCode}）：{detail}");
            }

            if (totalSize > 0 && bytes != totalSize)
            {
                throw new BootstrapException("DOWNLOAD_SIZE", $"压缩包不完整：期望 {totalSize} 字节，收到 {bytes} 字节");
            }

            return bytes;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BootstrapException("TRANSFER_TIMEOUT", "压缩包下载连续两分钟没有进展");
        }
        finally { Stop(process); }
    }

    private static async Task<long> CopyAsync(Stream source, Stream target, long totalSize,
        IProgress<BootstrapProgress>? progress, CancellationTokenSource timeout, TimeSpan idleTimeout)
    {
        var buffer = new byte[256 * 1024];
        var watch = Stopwatch.StartNew();
        long bytes = 0;
        var lastReport = TimeSpan.Zero;
        void Report()
        {
            var total = totalSize > 0 ? $" / {totalSize / 1048576.0:N1} MiB" : " MiB";
            progress?.Report(new BootstrapProgress(BootstrapPhase.Transferring,
                $"已传输 {bytes / 1048576.0:N1}{total}，{bytes / 1048576.0 / Math.Max(0.01, watch.Elapsed.TotalSeconds):N1} MiB/s（边下边解或落盘）",
                bytes, totalSize));
        }

        while (true)
        {
            timeout.CancelAfter(idleTimeout);
            var count = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (count == 0) { break; }
            await target.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            bytes += count;
            // 限制 UI 和日志更新频率，不为每个管道块投递一次消息。
            if (watch.Elapsed - lastReport >= TimeSpan.FromMilliseconds(250))
            {
                Report();
                lastReport = watch.Elapsed;
            }
        }

        Report();
        return bytes;
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); } }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
