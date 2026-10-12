using System.Diagnostics;
using System.Text;

namespace ServerSync.Core.Bootstrap;

/// <summary>独立首包日志记录阶段耗时、传输进展及异常堆栈，避免只留下“失败”。</summary>
internal sealed class BootstrapDiagnostics : IProgress<BootstrapProgress>, IDisposable
{
    private readonly IProgress<BootstrapProgress>? _progress;
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private BootstrapPhase? _phase;
    private TimeSpan _lastEntry;
    private StreamWriter? _writer;

    internal BootstrapDiagnostics(string host, string remotePath, string localPath,
        bool storedDownload, IProgress<BootstrapProgress>? progress)
    {
        _progress = progress;
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ServerSync", "logs");
            Directory.CreateDirectory(directory);
            LogPath = Path.Combine(directory, $"bootstrap-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
            _writer = new StreamWriter(LogPath, false, Encoding.UTF8) { AutoFlush = true };
            Write($"首包下载：{host}:{remotePath} → {localPath}；完整下载后解压={storedDownload}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal string? LogPath { get; }

    public void Report(BootstrapProgress value)
    {
        if (_phase != value.Phase || _watch.Elapsed - _lastEntry >= TimeSpan.FromSeconds(10))
        {
            Write($"{value.Phase}：{value.Message}");
            _lastEntry = _watch.Elapsed;
            _phase = value.Phase;
        }

        _progress?.Report(value);
    }

    internal void Write(string message)
    {
        try { _writer?.WriteLine($"{DateTimeOffset.Now:O} +{_watch.Elapsed.TotalSeconds:N2}s {message}"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _writer?.Dispose();
}
