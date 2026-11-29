using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ServerSync.Core.Models;
using ServerSync.Core.Observability;

namespace ServerSync.App.Views;

/// <summary>通过 SSH 浏览远端目录的模态选择窗口。</summary>
public partial class RemoteDirectoryPickerWindow : Window
{
    private readonly Workspace _source;
    private readonly RemoteDirectoryBrowser _browser = new();
    private readonly ObservableCollection<RemoteDirectoryItem> _directories = [];
    private bool _isBusy;
    private readonly bool _create;

    public RemoteDirectoryPickerWindow(
        Workspace source,
        string? browseRoot,
        string? initialPath,
        bool create = false)
    {
        InitializeComponent();

        _source = source;
        _create = create;
        if (create) { Title = "创建远端目录"; }
        BrowseRootPath = NormalizeOrFallback(browseRoot, initialPath);
        PathBox.Text = NormalizeOrFallback(initialPath, BrowseRootPath);
        DirectoryList.ItemsSource = _directories;
        Loaded += OnLoaded;
    }

    public string BrowseRootPath { get; }

    public string SelectedPath { get; private set; } = string.Empty;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await RefreshAsync();
        if (_create) { NewDirectoryBox.Focus(); }
        else { PathBox.Focus(); PathBox.SelectAll(); }
    }

    private async void OnNavigateClick(object sender, RoutedEventArgs e) =>
        await RefreshAsync();

    private async void OnParentClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        try
        {
            PathBox.Text = ParentPath(NormalizeRemotePath(PathBox.Text));
            await RefreshAsync();
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await RefreshAsync();
    }

    private async void OnDirectoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_isBusy || DirectoryList.SelectedItem is not RemoteDirectoryItem item)
        {
            return;
        }

        PathBox.Text = item.FullPath;
        await RefreshAsync();
        e.Handled = true;
    }

    private void OnDirectorySelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_isBusy && DirectoryList.SelectedItem is RemoteDirectoryItem item)
        {
            PathBox.Text = item.FullPath;
            StatusText.Text = $"已选中 {item.FullPath}，点击“选择此目录”确认，或双击进入";
        }
    }

    private async void OnNewDirectoryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await CreateDirectoryAsync();
    }

    private async void OnCreateClick(object sender, RoutedEventArgs e) =>
        await CreateDirectoryAsync();

    private async Task CreateDirectoryAsync()
    {
        if (_isBusy)
        {
            return;
        }

        string path;
        try
        {
            path = NormalizeRemotePath(PathBox.Text);
            RemoteDirectoryBrowser.ValidateSubdirName(NewDirectoryBox.Text.Trim());
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        var name = NewDirectoryBox.Text.Trim();
        SetBusy(true);
        StatusText.Text = $"正在创建 {path.TrimEnd('/')}/{name}…";

        try
        {
            await _browser.CreateSubdirAsync(CreateWorkspace(path), name);
            NewDirectoryBox.Clear();
            PathBox.Text = CombinePath(path, name);
            StatusText.Text = $"已创建 {PathBox.Text}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"创建失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }

        if (!_isBusy && PathBox.Text.Length > 0 && StatusText.Text.StartsWith("已创建", StringComparison.Ordinal))
        {
            await RefreshAsync();
            StatusText.Text = $"已创建 {PathBox.Text}；点击“选择此目录”确认";
        }
    }

    private void OnSelectClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        try
        {
            var path = NormalizeRemotePath(PathBox.Text);
            SelectedPath = path;
            DialogResult = true;
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async Task RefreshAsync()
    {
        if (_isBusy)
        {
            return;
        }

        string path;
        try
        {
            path = NormalizeRemotePath(PathBox.Text);
        }
        catch (ArgumentException ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        SetBusy(true);
        StatusText.Text = $"正在读取 {path}…";

        try
        {
            var names = await _browser.ListAsync(CreateWorkspace(path));
            _directories.Clear();
            foreach (var name in names.Distinct(StringComparer.Ordinal))
            {
                _directories.Add(new(name, CombinePath(path, name)));
            }

            StatusText.Text = _directories.Count == 0
                ? "当前目录下没有子文件夹"
                : $"当前目录下有 {_directories.Count} 个子文件夹";
        }
        catch (Exception ex)
        {
            _directories.Clear();
            StatusText.Text = $"读取失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private Workspace CreateWorkspace(string path) => new()
    {
        Name = _source.Name,
        SshHost = _source.SshHost,
        SshUser = _source.SshUser,
        SshPort = _source.SshPort,
        LocalPath = _source.LocalPath,
        RemotePath = path,
        RemoteRootPath = BrowseRootPath,
    };

    private void SetBusy(bool value)
    {
        _isBusy = value;
        PathBox.IsEnabled = !value;
        NavigateButton.IsEnabled = !value;
        ParentButton.IsEnabled = !value;
        DirectoryList.IsEnabled = !value;
        NewDirectoryBox.IsEnabled = !value;
        CreateButton.IsEnabled = !value;
        SelectButton.IsEnabled = !value;
    }

    private static string NormalizeOrFallback(string? preferred, string? fallback)
    {
        foreach (var candidate in new[] { preferred, fallback, "~" })
        {
            try
            {
                return NormalizeRemotePath(candidate);
            }
            catch (ArgumentException)
            {
                // 继续尝试下一候选路径。
            }
        }

        return "~";
    }

    private static string NormalizeRemotePath(string? value)
    {
        var path = value?.Trim().Replace('\\', '/') ?? string.Empty;
        if (path.Length == 0)
        {
            throw new ArgumentException("远端目录不能为空");
        }

        if (!path.StartsWith('/') && !path.StartsWith("~/", StringComparison.Ordinal) && path != "~")
        {
            throw new ArgumentException("远端目录必须是绝对路径或以 ~/ 开头");
        }

        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static string ParentPath(string path)
    {
        if (path is "/" or "~")
        {
            return path;
        }

        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    private static string CombinePath(string parent, string child) =>
        parent == "/" ? $"/{child}" : $"{parent.TrimEnd('/')}/{child}";

    private sealed record RemoteDirectoryItem(string Name, string FullPath);
}
