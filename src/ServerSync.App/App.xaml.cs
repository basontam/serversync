using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using ServerSync.App.ViewModels;
using ServerSync.App.Views;

namespace ServerSync.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\ServerSync.SingleInstance.v1";
    private const string ActivationEventName = "Local\\ServerSync.Activate.v1";
    private const int SwRestore = 9;

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activationEvent;
    private Thread? _activationThread;
    private volatile bool _isExiting;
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
        if (!TryBecomeSingleInstance())
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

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

        StartActivationListener();
        _startupCompleted = true;
    }

    private void OnTrayLeftMouseDown(object sender, RoutedEventArgs e) => ShowMainWindow();

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_mainVm!);
            MainWindow = _mainWindow;
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();

        var handle = new WindowInteropHelper(_mainWindow).Handle;
        if (handle != IntPtr.Zero)
        {
            ShowWindow(handle, SwRestore);
            SetForegroundWindow(handle);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        _activationEvent?.Set();
        _activationThread?.Join(TimeSpan.FromSeconds(1));

        if (_mainVm is not null)
        {
            _mainVm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _tray?.Dispose();
        _activationEvent?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private bool TryBecomeSingleInstance()
    {
        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: SingleInstanceMutexName,
            createdNew: out var createdNew);

        if (createdNew)
        {
            _activationEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: ActivationEventName,
                createdNew: out _);
            return true;
        }

        _singleInstanceMutex.Dispose();
        _singleInstanceMutex = null;
        return false;
    }

    private static void SignalExistingInstance()
    {
        // 首个进程可能刚拿到互斥量，给它一点时间完成激活信号的创建。
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var activationEvent = EventWaitHandle.OpenExisting(ActivationEventName);
                activationEvent.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private void StartActivationListener()
    {
        if (_activationEvent is null)
        {
            return;
        }

        _activationThread = new Thread(() =>
        {
            while (!_isExiting && _activationEvent.WaitOne())
            {
                if (_isExiting)
                {
                    break;
                }

                Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            }
        })
        {
            IsBackground = true,
            Name = "ServerSync 单实例激活监听"
        };
        _activationThread.Start();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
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
