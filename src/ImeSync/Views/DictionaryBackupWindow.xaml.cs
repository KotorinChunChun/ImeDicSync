using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed partial class DictionaryBackupWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly DictionaryId initialDictionary;
    private bool busy;
    private IReadOnlyList<TargetOption> targets = [];
    private IReadOnlyDictionary<uint, string> parts = new Dictionary<uint, string>();
    private IReadOnlyList<BackupRow> rows = [];

    public DictionaryBackupWindow(LocalDictionaryService service, DictionaryId dictionary)
    {
        this.service = service;
        initialDictionary = dictionary;
        InitializeComponent();
        Title = AppInfo.WindowTitle("辞書バックアップ");
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await WithBusyAsync(async () =>
    {
        var state = await service.RefreshAsync();
        var generations = await service.ListDictionaryBackupsAsync();
        parts = (await service.GetPartsOfSpeechAsync(initialDictionary.Ime)).ToLookup(part => part.Code)
            .ToDictionary(group => group.Key, group => group.First().Name);
        targets = state.Dictionaries.Where(model => model.Id.Ime == initialDictionary.Ime && model.ExcludedEntryCount == 0)
            .Select(model => new TargetOption(model.Id, model.Name)).ToArray();
        TargetPicker.ItemsSource = targets;
        var options = generations.Where(item => item.Dictionary.Ime == initialDictionary.Ime)
            .OrderByDescending(item => item.Dictionary == initialDictionary).Select(item => new GenerationOption(item)).ToArray();
        GenerationPicker.ItemsSource = options;
        GenerationPicker.SelectedItem = options.FirstOrDefault(item => item.Generation.Dictionary == initialDictionary);
        await LoadGenerationAsync();
    });

    private async void Generation_Changed(object sender, SelectionChangedEventArgs e) => await WithBusyAsync(LoadGenerationAsync);

    private async Task LoadGenerationAsync()
    {
        TargetPicker.SelectedItem = GenerationPicker.SelectedItem is GenerationOption option
            ? targets.SingleOrDefault(item => item.Id == option.Generation.Dictionary) : null;
        await LoadDifferencesAsync();
    }

    private async void Target_Changed(object sender, SelectionChangedEventArgs e) => await WithBusyAsync(LoadDifferencesAsync);

    private async Task LoadDifferencesAsync()
    {
        rows = [];
        Differences.ItemsSource = rows;
        if (GenerationPicker.SelectedItem is not GenerationOption generation)
        {
            Status.Text = GenerationPicker.Items.Count == 0 ? "このIMEの辞書バックアップはありません。" : "バックアップの世代を選んでください。";
            return;
        }
        if (TargetPicker.SelectedItem is not TargetOption target)
        {
            Status.Text = targets.Count == 0 ? "このIMEに復元先の辞書を作成してください。" : "復元先の辞書を選んでください。";
            return;
        }
        var preview = await service.PreviewDictionaryRestoreAsync(generation.Generation.Id, target.Id);
        rows = preview.Differences.Select(item => new BackupRow(item,
            parts.GetValueOrDefault(item.Saved.PartOfSpeech, item.Saved.PartOfSpeech.ToString(CultureInfo.InvariantCulture)))).ToArray();
        Differences.ItemsSource = rows;
        Status.Text = rows.Count == 0 ? "復元する差分はありません。" : $"復元できる単語 {rows.Count(row => row.CanSelect)} 件";
    }

    private async void Restore_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(async () =>
    {
        if (GenerationPicker.SelectedItem is not GenerationOption generation || TargetPicker.SelectedItem is not TargetOption target)
        {
            return;
        }
        var selected = rows.Where(row => row.Selected).Select(row => row.Difference.Id).ToArray();
        DictionaryBackupRestoreResult result;
        try
        {
            result = await service.RestoreDictionaryBackupAsync(generation.Generation.Id, target.Id, selected);
        }
        finally
        {
            await LoadDifferencesAsync();
        }
        Status.Text = result.Restored == selected.Length ? $"{result.Restored}件を復元しました。" :
            $"辞書で復元を確認できた単語は {result.Restored}/{selected.Length} 件です。";
        if (result.State.Messages.FirstOrDefault() is { } message)
        {
            Status.Text += $"　{message}";
        }
    });

    private void Difference_Toggled(object sender, RoutedEventArgs e)
    {
        // Let the checkbox binding update the selected model before counting rows.
        Dispatcher.BeginInvoke(UpdateRestoreButton);
    }

    private void UpdateRestoreButton() => RestoreButton.IsEnabled = !busy && rows.Any(row => row.Selected);

    private async Task WithBusyAsync(Func<Task> action)
    {
        if (busy || !IsLoaded)
        {
            return;
        }
        busy = true;
        Pickers.IsEnabled = Differences.IsEnabled = false;
        UpdateRestoreButton();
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
            Pickers.IsEnabled = Differences.IsEnabled = true;
            UpdateRestoreButton();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = busy;

    private sealed record TargetOption(DictionaryId Id, string Name);

    private sealed record GenerationOption(DictionaryBackupSummary Generation)
    {
        public string Name => $"{Generation.Name}　{Generation.SavedAt.LocalDateTime:yyyy/MM/dd HH:mm:ss}　{Reason}　{Generation.WordCount}件";

        private string Reason => Generation.Reason switch
        {
            DictionaryBackupReason.Import => "取り込み前",
            DictionaryBackupReason.Deletion => "削除前",
            DictionaryBackupReason.Copy => "コピー前",
            DictionaryBackupReason.WordEdit => "単語の変更前",
            _ => "同期設定変更前"
        };
    }

    private sealed class BackupRow(DictionaryBackupDiff difference, string part)
    {
        public DictionaryBackupDiff Difference { get; } = difference;
        public string Reading => Difference.Saved.Reading;
        public string Surface => Difference.Saved.Surface;
        public string Part { get; } = part;
        public string CurrentComment => Difference.Current?.Comment ?? "—";
        public string SavedComment => Difference.Saved.Comment;
        public string Result => Difference.BlockedReason ?? (Difference.Current is null ? "単語を追加" : "コメントを戻す");
        public string SelectionName => $"{Surface}を復元";
        public bool CanSelect => Difference.BlockedReason is null;
        public bool Selected { get; set; }
    }
}
