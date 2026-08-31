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
    public ProcessException(string message, ProcessResult? result = null)
        : base(message)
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

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new ProcessException($"无法启动进程 {executable}：{ex.Message}");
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
