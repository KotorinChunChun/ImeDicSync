using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed partial class DictionaryCopyWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly ImeDictionary source;
    private readonly IReadOnlyList<DictionaryWord> selected;
    private readonly IReadOnlyDictionary<ImeKind, IReadOnlyList<PartOfSpeech>> parts;
    private WordCopyPreview? preview;
    private ConflictRow[] conflicts = [];
    private bool ready;
    private bool applying;
    private int revision;

    public DictionaryCopyWindow(LocalDictionaryService service, ImeDictionary source, IReadOnlyList<DictionaryWord> selected,
        IReadOnlyList<ImeDictionary> dictionaries, IReadOnlyDictionary<ImeKind, IReadOnlyList<PartOfSpeech>> parts)
    {
        this.service = service;
        this.source = source;
        this.selected = selected;
        this.parts = parts;
        InitializeComponent();
        Title = AppInfo.WindowTitle("辞書のコピー");
        SourceName.Text = $"コピー元　{Describe(source)}";
        AllScope.Content = $"辞書全体（{source.Words.Count:N0}語）";
        SelectedScope.Content = $"選択した単語（{selected.Count:N0}語）";
        SelectedScope.IsEnabled = selected.Count > 0;
        if (selected.Count == 0) AllScope.IsChecked = true;
        else SelectedScope.IsChecked = true;
        Destination.ItemsSource = dictionaries.Where(item => item.Id != source.Id && item.ExcludedEntryCount == 0)
            .OrderBy(item => item.Id.Ime).ThenBy(item => item.Name, StringComparer.CurrentCulture)
            .GroupBy(Describe).SelectMany(group => group.Select(item =>
                new Target(item, group.Count() == 1 ? group.Key : $"{group.Key}（{item.Id.Value}）"))).ToArray();
        if (Destination.Items.Count == 1) Destination.SelectedIndex = 0;
    }

    public LocalDictionaryState? Result { get; private set; }
    public bool Moved { get; private set; }
    private void Move_Changed(object sender, RoutedEventArgs e) => UpdateApplyButton();
    private IReadOnlyList<DictionaryWord>? Scope => AllScope.IsChecked == true ? null : selected;

    private static string Describe(ImeDictionary dictionary) =>
        $"{(dictionary.Id.Ime == ImeKind.Google ? "Google日本語入力" : "Microsoft IME")}「{dictionary.Name}」";

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ready = true;
        await RefreshPreviewAsync();
    }

    private async void Input_Changed(object sender, RoutedEventArgs e) => await RefreshPreviewAsync();
    private async void Destination_Changed(object sender, SelectionChangedEventArgs e) => await RefreshPreviewAsync();
    private async void Preview_Click(object sender, RoutedEventArgs e) => await RefreshPreviewAsync();
    private void Window_Closed(object sender, EventArgs e) { ready = false; revision++; }
    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = applying;

    private async Task RefreshPreviewAsync()
    {
        if (!ready || applying) return;
        var current = ++revision;
        preview = null;
        conflicts = [];
        ApplyButton.IsEnabled = false;
        MoveWords.IsEnabled = false;
        DecisionPanel.Visibility = Visibility.Collapsed;
        SkipList.Visibility = Visibility.Collapsed;
        Summary.Text = "";
        if (Destination.SelectedItem is not Target target)
        {
            Status.Text = Destination.Items.Count == 0 ? "コピー先にできる別の辞書がありません。" : "コピー先の辞書を選んでください。";
            return;
        }
        Status.Text = "コピーの内容を確認しています…";
        try
        {
            var result = await service.PreviewDictionaryCopyAsync(source.Id, target.Dictionary.Id, Scope);
            if (current != revision) return;
            preview = result;
            conflicts = result.Conflicts.Select(conflict => new ConflictRow(conflict,
                conflict.Options.Select(option => FormatOption(option, target)).ToArray(), UpdateApplyButton)).ToArray();
            ConflictsList.ItemsSource = conflicts;
            DecisionPanel.Visibility = conflicts.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            SkipList.ItemsSource = result.Skipped.Select(item => $"{item.Word.Reading}　{item.Word.Surface}　{item.Reason}").ToArray();
            SkipList.Visibility = result.Skipped.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary.Text = $"追加 {result.Added:N0}　更新 {result.Updated:N0}　変更なし {result.Unchanged:N0}　統合で減る登録 {result.Consolidated:N0}　選択待ち {conflicts.Length:N0}　対象外 {result.Skipped.Count:N0}";
            if (result.AffectedDestinations.Count > 0)
                Summary.Text += Environment.NewLine + "変更が届く同期先　" + string.Join("、", result.AffectedDestinations);
            MoveWords.IsEnabled = result.CanMove;
            if (!result.CanMove) MoveWords.IsChecked = false;
            Status.Text = result.Added + result.Updated + conflicts.Length == 0 ? "コピー先に反映する変更はありません。" : "";
            UpdateApplyButton();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (current == revision) Status.Text = error.Message;
        }
    }

    private Option FormatOption(WordCopyOption option, Target target)
    {
        var word = option.Word;
        var id = option.FromSource ? source.Id : target.Dictionary.Id;
        var part = parts.GetValueOrDefault(id.Ime)?.FirstOrDefault(item => item.Code == word.PartOfSpeech)?.Name
            ?? $"品詞 {word.PartOfSpeech}";
        var side = option.FromSource ? "コピー元" : "コピー先";
        var comment = string.IsNullOrEmpty(word.Comment) ? "コメントなし" : $"コメント「{word.Comment}」";
        var observed = option.ObservedAt?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss") ?? "不明";
        var variant = string.IsNullOrEmpty(word.Variant) ? "" : $"　属性「{word.Variant}」";
        return new(option.Id, $"{side}　{word.Reading}　{word.Surface}　{part}　{comment}{variant}　変更検知 {observed}");
    }

    private void UpdateApplyButton()
    {
        if (ApplyButton is null) return;
        bool move = MoveWords?.IsChecked == true;
        ApplyButton.Content = move ? "移動する" : "コピーする";
        ApplyButton.IsEnabled = !applying && preview is not null &&
            (move ? preview.CanMove : preview.Added + preview.Updated + conflicts.Length > 0) &&
            conflicts.All(row => row.Choice is not null);
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (applying || preview is not { } current || Destination.SelectedItem is not Target target ||
            conflicts.Any(row => row.Choice is null)) return;
        bool move = MoveWords.IsChecked == true;
        if (move && ChoiceWindow.Select(this, "単語を移動",
            $"{Describe(source)}から{Describe(target.Dictionary)}へ移動します。元の辞書からの削除は同期先にも反映されます。",
            "移動する") is null) return;
        applying = true;
        Settings.IsEnabled = DecisionPanel.IsEnabled = ApplyButton.IsEnabled = false;
        Status.Text = "コピーしています…";
        try
        {
            var choices = conflicts.ToDictionary(row => row.Conflict.Id, row => row.Choice!.Id);
            Result = await service.ApplyDictionaryCopyAsync(source.Id, target.Dictionary.Id, Scope, current.Fingerprint, choices, move);
            Moved = move;
            applying = false;
            DialogResult = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            applying = false;
            Settings.IsEnabled = DecisionPanel.IsEnabled = true;
            await RefreshPreviewAsync();
            Status.Text = error.Message;
        }
    }

    private sealed record Target(ImeDictionary Dictionary, string Name);
    private sealed record Option(string Id, string Name);
    private sealed class ConflictRow(WordCopyConflict conflict, IReadOnlyList<Option> options, Action changed)
    {
        public WordCopyConflict Conflict => conflict;
        public string Name => $"{conflict.Reading}　{conflict.Surface}";
        public IReadOnlyList<Option> Options => options;

        public Option? Choice
        {
            get;
            set { if (field != value) { field = value; changed(); } }
        }
    }
}
