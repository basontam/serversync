using System.IO;
using System.Windows;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using ServerSync.App.ViewModels;
using ServerSync.App.Views;

namespace ServerSync.App;

public partial class App : Application
{
    private TaskbarIcon? _tray;
    private MainViewModel? _mainVm;
    private MainWindow? _mainWindow;

    /// <summary>
    /// 启动阶段（窗口尚未完成首绘）出 XAML 错误时，**不** swallow —— fail fast，
    /// 让进程崩并留下完整堆栈日志。运行期异常则 swallow 保住长跑的托盘进程。
    /// </summary>
    private bool _startupCompleted;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 三通道崩溃诊断。托盘应用后台跑 SessionMonitor 轮询 + 各种 SFTP 操作，
        // UI 线程 / 非托管 / Task 任何一处漏接都会让崩溃沉默（沙箱外尤甚）。
        DispatcherUnhandledException += (_, args) =>
        {
            CrashLog.Write("UI", args.Exception);
            // 启动阶段不 swallow，让进程崩；启动完成后 swallow，保住长跑托盘
            args.Handled = _startupCompleted;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashLog.Write("NonUI", args.ExceptionObject as Exception
                ?? new Exception(args.ExceptionObject.ToString()));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashLog.Write("Task", args.Exception);
            args.SetObserved();
        };

        _tray = (TaskbarIcon)FindResource("TrayIcon");

        _mainVm = new MainViewModel();
        ShowMainWindow();

        if (_mainVm.IsEngineReady)
        {
            _ = _mainVm.StartMonitoringCommand.ExecuteAsync(null);
        }

        _startupCompleted = true;
    }

    private void OnOpenMainWindow(object sender, RoutedEventArgs e) => ShowMainWindow();

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_mainVm!);
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mainVm is not null)
        {
            _mainVm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _tray?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>
/// 三通道异常统一落盘到 %LOCALAPPDATA%\ServerSync\logs\crash-<时间戳>-<通道>.log，
/// 与 StateStore/JSONL 历史日志同目录。每次崩溃留一个文件，便于按时间序查。
/// </summary>
internal static class CrashLog
{
    internal static void Write(string channel, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ServerSync", "logs");
            Directory.CreateDirectory(dir);

            var file = Path.Combine(dir,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{channel}.log");
            File.WriteAllText(file,
                $"[channel] {channel}\n" +
                $"[time]    {DateTimeOffset.Now:O}\n" +
                $"[version] {typeof(App).Assembly.GetName().Version}\n\n" +
                $"{ex}\n");
        }
        catch
        {
            // 日志失败只能吞——不能因写日志再抛
        }
    }
}
