namespace ServerSync.Core.Services;

/// <summary>
/// 远端子目录 ComboBox 的选择策略。
/// 刷新 ItemsSource 时，WPF 可能自动选择第一项；该选择不是用户操作，不能写回工作区。
/// </summary>
public static class RemoteDirectorySelectionPolicy
{
    /// <summary>只有非刷新期间的真实非空选择才允许修改 RemotePath。</summary>
    public static bool ShouldPersistSelection(string? value, bool isRefreshing) =>
        !isRefreshing && !string.IsNullOrWhiteSpace(value);
}
