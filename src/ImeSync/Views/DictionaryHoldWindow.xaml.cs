using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class DictionaryHoldWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly DictionaryId? initial;
    private bool busy;

    public bool Rechecked { get; private set; }

    public DictionaryHoldWindow(LocalDictionaryService service, DictionaryId? selected = null)
    {
        this.service = service;
        initial = selected;
        InitializeComponent();
        Title = AppInfo.WindowTitle("保留中の辞書");
        UpdateButtons();
    }

    private async void LoadHold(object sender, RoutedEventArgs args) => await RunAsync(() => LoadList(initial));

    private async Task LoadList(DictionaryId? selected, DictionaryHoldView? confirmed = null)
    {
        var held = (await service.GetDictionaryHoldsAsync()).ToList();
        if (selected is not null && held.All(hold => hold.Dictionary != selected))
        {
            held.Add(confirmed ?? await service.GetDictionaryHoldAsync(selected));
        }
        DictionaryPicker.ItemsSource = held;
        DictionaryPicker.SelectedItem = held.FirstOrDefault(hold => hold.Dictionary == selected) ?? held.FirstOrDefault();
        UpdateSelection();
    }

    private void Dictionary_Changed(object sender, SelectionChangedEventArgs args) => UpdateSelection();
    private void Reason_Changed(object sender, SelectionChangedEventArgs args) => UpdateButtons();

    private void UpdateSelection()
    {
        var hold = DictionaryPicker.SelectedItem as DictionaryHoldView;
        Issues.ItemsSource = hold?.Issues;
        if (hold?.IsHeld == true) Issues.SelectedIndex = 0;
        ToolPath.Visibility = Visibility.Collapsed;
        Status.Text = hold?.IsHeld == true ? "" : hold is null ? "保留中の辞書はありません。" : "この辞書の保留はありません。";
        UpdateButtons();
    }

    private async void Open_Click(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (DictionaryPicker.SelectedItem is not DictionaryHoldView hold || Issues.SelectedItem is not DictionaryHoldIssue issue) return;
        var result = await service.OpenDictionaryHoldToolAsync(hold.Dictionary, issue.Dictionary.Ime, issue.Dictionary);
        ToolPath.Text = result.MicrosoftDictionaryPath ?? "";
        ToolPath.Visibility = result.MicrosoftDictionaryPath is null ? Visibility.Collapsed : Visibility.Visible;
        Status.Text = $"辞書ツールで「{issue.Name}」を選び、修正を保存してから再確認してください。";
    });

    private async void Recheck_Click(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (DictionaryPicker.SelectedItem is not DictionaryHoldView hold) return;
        var result = await service.RecheckDictionaryHoldAsync(hold.Dictionary);
        Rechecked = true;
        await LoadList(hold.Dictionary, result.Hold);
        Status.Text = result.Hold.IsHeld ? "この辞書の保留が続いています。" : "辞書の読み直しと同期処理を実行し、保留が解消されました。";
        if (result.Messages.FirstOrDefault(message => message.StartsWith("PC間同期　", StringComparison.Ordinal)) is { } cloudError)
        {
            Status.Text += $" {cloudError}";
        }
    });

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        UpdateButtons();
        try
        {
            await action();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = error.Message;
        }
        finally
        {
            busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        DictionaryPicker.IsEnabled = !busy;
        OpenTool.IsEnabled = !busy && Issues.SelectedItem is DictionaryHoldIssue;
        Recheck.IsEnabled = !busy && DictionaryPicker.SelectedItem is DictionaryHoldView;
    }

    private void Window_Closing(object? sender, CancelEventArgs args) => args.Cancel = busy;
}
