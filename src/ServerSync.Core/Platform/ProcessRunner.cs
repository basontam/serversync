using System.Diagnostics;
using System.Text;

namespace ServerSync.Core.Platform;

public sealed record ProcessResult(
    string Executable,
    IReadOnlyList<string> Arguments,
    string StdOut,
    string StdErr,
    int ExitCode)
{
    public bool Success => ExitCode == 0;

    public string Combined =>
        string.Join(
            Environment.NewLine,
            new[] { StdOut, StdErr }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>可复制到终端复现的命令行。</summary>
    public string DisplayCommand =>
        string.Join(' ', new[] { Executable }.Concat(Arguments).Select(Quote));

    private static string Quote(string v) =>
        v.Length > 0 && v.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:=@%+,~".Contains(c))
            ? v
            : '"' + v.Replace("\"", "\\\"") + '"';
}

public sealed class ProcessException : Exception
{
    public ProcessException(
        string message,
        ProcessResult? result = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Result = result;
    }

    public ProcessResult? Result { get; }
}

/// <summary>
/// 外部进程执行器。
/// 相比原版 macOS 的 ShellCommand，修掉了两个问题：
///   1. 超时用 Kill(entireProcessTree: true)，能杀掉 ssh|tar 这类管道的内层进程
///      （原版 SIGTERM 只能杀外层）
///   2. 强制 UTF-8 编码，避免中文路径乱码
/// </summary>
public sealed class ProcessRunner
{
    // 同一个客户端内的 SSH 操作统一排队，避免启动扫描、体检、会话探测时
    // 同时拉起多个 ssh.exe，减少 Windows 进程启动抖动和远端容器压力。
    private static readonly SemaphoreSlim SshProcessGate = new(1, 1);

    public async Task<ProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        string? workingDirectory = null,
        Action<string>? onOutputLine = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        if (!string.IsNullOrEmpty(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }
        else
        {
            // 如果启动器的当前目录已被移动或删除，Process.Start 会把它误报为
            // “找不到文件”。使用应用目录作为稳定回退目录。
            try
            {
                if (!Directory.Exists(Environment.CurrentDirectory))
                {
                    psi.WorkingDirectory = AppContext.BaseDirectory;
                }
            }
            catch
            {
                psi.WorkingDirectory = AppContext.BaseDirectory;
            }
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (stdout)
            {
                stdout.AppendLine(e.Data);
            }

            onOutputLine?.Invoke(e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (stderr)
            {
                stderr.AppendLine(e.Data);
            }

            onOutputLine?.Invoke(e.Data);
        };

        var sshGateHeld = false;
        if (IsSshExecutable(executable))
        {
            await SshProcessGate.WaitAsync(ct).ConfigureAwait(false);
            sshGateHeld = true;
        }

        try
        {
            Exception? startException = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    process.Start();
                    startException = null;
                    break;
                }
                catch (Exception ex)
                {
                    startException = ex;
                    if (attempt == 1 || !IsStartRetryable(ex))
                    {
                        break;
                    }

                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }

            if (startException is not null)
            {
                var directory = string.IsNullOrWhiteSpace(psi.WorkingDirectory)
                    ? Environment.CurrentDirectory
                    : psi.WorkingDirectory;
                throw new ProcessException(
                    $"无法启动进程 {executable}（工作目录：{directory}；文件存在：{File.Exists(executable)}；已重试 1 次）：{startException.Message}",
                    innerException: startException);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource();
        if (timeout.HasValue)
        {
            timeoutCts.CancelAfter(timeout.Value);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);

            if (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new ProcessException(
                    $"进程超时（{timeout!.Value.TotalSeconds:0.#}s）：{executable}");
            }

            throw;
        }

        string outText, errText;
        lock (stdout)
        {
            outText = stdout.ToString();
        }

        lock (stderr)
        {
            errText = stderr.ToString();
        }

            return new ProcessResult(
                executable,
                arguments,
                outText.TrimEnd(),
                errText.TrimEnd(),
                process.ExitCode);
        }
        finally
        {
            if (sshGateHeld)
            {
                SshProcessGate.Release();
            }
        }
    }

    private static bool IsSshExecutable(string executable) =>
        string.Equals(Path.GetFileName(executable), "ssh.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsStartRetryable(Exception exception) =>
        exception is System.ComponentModel.Win32Exception or
            FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException;

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                // 关键：entireProcessTree 才能杀掉管道内层进程
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已自行退出，忽略
        }
    }
}
