using System.ComponentModel;
using System.IO;
using System.Windows;

namespace ImeSync;

internal partial class DictionaryExportWindow : Window
{
    private sealed record FormatOption(ImeKind Ime, string Name);

    private readonly LocalDictionaryService service;
    private readonly DictionaryId dictionary;
    private DictionaryExportPreview? confirmed;
    private bool busy;

    public DictionaryExportWindow(LocalDictionaryService service, DictionaryId id)
    {
        this.service = service;
        dictionary = id;
        InitializeComponent();
        Title = AppInfo.WindowTitle("辞書を書き出す");
        FormatPicker.ItemsSource = new FormatOption[]
        {
            new(ImeKind.Microsoft, "Microsoft IME"),
            new(ImeKind.Google, "Google日本語入力")
        };
        FormatPicker.SelectedIndex = id.Ime == ImeKind.Microsoft ? 0 : 1;
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (documents.Length > 0) OutputPath.Text = Path.Combine(documents, "ImeDicSync辞書.txt");
        UpdateButtons();
    }

    private void Draft_Changed(object sender, RoutedEventArgs args)
    {
        if (!IsInitialized) return;
        confirmed = null;
        Issues.ItemsSource = null;
        Status.Text = "";
        UpdateButtons();
    }

    private async void Preview_Click(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (FormatPicker.SelectedItem is not FormatOption format) return;
        confirmed = null;
        Issues.ItemsSource = null;
        var preview = await service.PreviewDictionaryExportAsync(dictionary, format.Ime, OutputPath.Text);
        confirmed = preview;
        Issues.ItemsSource = preview.Issues;
        Status.Text = $"{preview.DictionaryName}　出力 {preview.OutputCount}件、除外 {preview.SkippedCount}件、変更 {preview.Issues.Count(issue => !issue.Skipped)}件";
    });

    private async void Save_Click(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (confirmed is not { } preview) return;
        confirmed = null;
        var saved = await service.ExportDictionaryAsync(dictionary, preview.Format, preview.OutputPath, preview.Confirmation);
        Status.Text = $"{saved.OutputCount}件を書き出しました。{saved.OutputPath}";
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
        FormatPicker.IsEnabled = OutputPath.IsEnabled = !busy;
        Preview.IsEnabled = !busy && FormatPicker.SelectedItem is FormatOption && !string.IsNullOrWhiteSpace(OutputPath.Text);
        Save.IsEnabled = !busy && confirmed?.CanSave == true;
    }

    private void Window_Closing(object? sender, CancelEventArgs args) => args.Cancel = busy;
}
