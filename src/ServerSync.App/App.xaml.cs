using System.IO;
using System.Windows;
using Hardcodet.Wpf.TaskbarNotification;
using ServerSync.App.ViewModels;
using ServerSync.App.Views;

namespace ServerSync.App;

public partial class App : Application
{
    private TaskbarIcon? _tray;
    private MainViewModel? _mainVm;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 未处理异常兜底：沙箱下 MessageBox 永远无人按，所以同时写文件便于事后诊断
        DispatcherUnhandledException += (_, args) =>
        {
            const string dump = @"C:\Users\example-user\WorkBuddy\ServerSync\_wpf.fatal.log";
            try
            {
                File.WriteAllText(dump, args.Exception.ToString());
            }
            catch
            {
                // 写日志本身失败只能吞
            }
        };

        _tray = (TaskbarIcon)FindResource("TrayIcon");

        _mainVm = new MainViewModel();
        ShowMainWindow();

        if (_mainVm.IsEngineReady)
        {
            _ = _mainVm.StartMonitoringCommand.ExecuteAsync(null);
        }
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
