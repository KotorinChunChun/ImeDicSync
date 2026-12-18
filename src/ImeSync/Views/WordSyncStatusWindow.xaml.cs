using System.Windows;

namespace ImeSync;

internal partial class WordSyncStatusWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly DictionaryId dictionary;
    private readonly DictionaryWord? initial;

    public WordSyncStatusWindow(LocalDictionaryService service, DictionaryId dictionary, DictionaryWord? initial)
    {
        this.service = service;
        this.dictionary = dictionary;
        this.initial = initial;
        InitializeComponent();
        Title = AppInfo.WindowTitle("単語の同期状況");
    }

    private async void Load(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            var parts = (await service.GetPartsOfSpeechAsync(dictionary.Ime)).ToList();
            if (initial is { } word && parts.All(part => part.Code != word.PartOfSpeech))
            {
                parts.Add(new PartOfSpeech(word.PartOfSpeech, word.PartOfSpeech.ToString()));
            }
            PartInput.ItemsSource = parts;
            PartInput.SelectedItem = parts.FirstOrDefault(part => part.Code == initial?.PartOfSpeech)
                ?? parts.FirstOrDefault();
            ReadingInput.Text = initial?.Reading ?? "";
            SurfaceInput.Text = initial?.Surface ?? "";
            if (initial is not null)
            {
                await RefreshAsync();
            }
            else
            {
                ReadingInput.Focus();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Messages.Text = error.Message;
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        string reading = ReadingInput.Text.Trim();
        string surface = SurfaceInput.Text.Trim();
        if (reading.Length == 0 || surface.Length == 0 || PartInput.SelectedItem is not PartOfSpeech part)
        {
            Messages.Text = "よみ、単語、品詞を指定してください。";
            return;
        }
        string variant = initial is not null && initial.Reading == reading && initial.Surface == surface &&
            initial.PartOfSpeech == part.Code ? initial.Variant : "";
        RefreshButton.IsEnabled = false;
        Stages.ItemsSource = null;
        Messages.Text = "確認中…";
        try
        {
            var result = await service.GetWordSyncStatusAsync(dictionary, new DictionaryWord(reading, surface, part.Code, Variant: variant));
            Stages.ItemsSource = result.Stages.Select(Present).ToArray();
            Messages.Text = string.Join("　", result.Messages);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Messages.Text = error.Message;
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private static StageRow Present(WordSyncStage stage) => new(stage.SyncName ?? "", stage.Site switch
    {
        "local" => "このPC",
        "candidate" => "このPCの変換候補",
        "cloud" => "同期先",
        _ => stage.DeviceAlias ?? stage.Device ?? "相手PC"
    }, stage.Ime switch
    {
        ImeKind.Microsoft => "Microsoft IME",
        ImeKind.Google => "Google日本語入力",
        _ => ""
    }, stage.Status switch
    {
        "present" => "登録を確認",
        "absent" => "削除を確認",
        "stored" => "保存済み",
        "pending" => "送信待ち",
        "not-configured" => "対象外",
        "not-observed" => "変更を未確認",
        "conflict" => "競合を解決してください",
        "candidate-registered" => "変換候補用に登録済み",
        "candidate-pending" => "変換候補用に登録待ち",
        "candidate-pending-removal" => "変換候補用から削除待ち",
        "candidate-native" => "既定の辞書に登録済み",
        "candidate-absent" => "変換候補用には未登録",
        _ => "未確認"
    }, stage.ConfirmedAt?.ToLocalTime().ToString("g") ?? "", stage.DeviceId, stage.DeviceAlias);

    private void Stages_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        AliasButton.IsEnabled = Stages.SelectedItem is StageRow { DeviceId: not null };

    private async void Alias_Click(object sender, RoutedEventArgs e)
    {
        if (Stages.SelectedItem is not StageRow { DeviceId: { } id } row) return;
        var dialog = new LocalTextWindow(this, "PC表示名", $"PC-{id[..8]} のこのPCでの表示名", row.Alias ?? "");
        if (dialog.ShowDialog() != true) return;
        try { await service.SetDeviceAliasAsync(id, dialog.Value); await RefreshAsync(); }
        catch (Exception error) { Messages.Text = error.Message; }
    }

    private sealed record StageRow(string Channel, string Location, string Ime, string Status, string Time,
        string? DeviceId, string? Alias);
}
