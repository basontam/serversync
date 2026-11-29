using System.Windows;
using System.Windows.Controls;
using ServerSync.Core.Terminal;

namespace ServerSync.App.Views;

public partial class ClaudeSessionPicker : Window
{
    private readonly IReadOnlyList<ClaudeSessionInfo> _rows;
    private bool _new;
    public string ConfirmedId { get; private set; } = "";

    public ClaudeSessionPicker(IReadOnlyList<ClaudeSessionInfo> rows, string current)
    {
        _rows = rows;
        InitializeComponent();
        Candidates.ItemsSource = rows;
        Candidates.SelectedItem = Find(current);
        IdBox.Text = current;
        Query.Focus();
    }

    private ClaudeSessionInfo? Find(string id) => _rows.FirstOrDefault(s =>
        s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Candidates is null) { return; }
        Candidates.SelectedItem = null;
        IdBox.Clear();
        _new = false;
        Confirm.Content = "确认选择";
        Confirm.IsEnabled = false;
        Candidates.ItemsSource = _rows.Where(s => s.Matches(Query.Text)).ToArray();
    }

    private void CandidateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Candidates.SelectedItem is ClaudeSessionInfo row) { IdBox.Text = row.Id; }
    }

    private void IdChanged(object sender, TextChangedEventArgs e)
    {
        _new = false;
        if (Candidates.SelectedItem is ClaudeSessionInfo selected &&
            !selected.Id.Equals(IdBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)) { Candidates.SelectedItem = null; }
        if (Confirm is not null)
        {
            Confirm.Content = "确认选择";
            Confirm.IsEnabled = Guid.TryParseExact(IdBox.Text.Trim(), "D", out _);
        }
    }

    private void NewClicked(object sender, RoutedEventArgs e)
    {
        Candidates.SelectedItem = null;
        IdBox.Clear();
        _new = true;
        Confirm.IsEnabled = true;
        Confirm.Content = "确认新会话";
    }

    private void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        var id = IdBox.Text.Trim().ToLowerInvariant();
        if (!_new && !Guid.TryParseExact(id, "D", out _)) { return; }
        if (!_new && Find(id)?.HasTranscript != true &&
            MessageBox.Show(this, $"未找到 {id} 的完整对话记录。仍绑定这个 ID？绑定不会补回历史消息。",
                "确认绑定", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) { return; }
        ConfirmedId = id;
        DialogResult = true;
    }
}
