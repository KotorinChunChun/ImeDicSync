using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class AddDictionaryWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly LocalDictionaryState initial;
    private readonly DictionaryId? previousSelection;
    private ImeKind targetIme;
    private DictionaryImportPreview? importPreview;
    private DictionaryCopyPreview? copyPreview;
    private bool rendering = true;
    private bool busy;

    private enum Method { Empty, Text, Binary }

    public AddDictionaryWindow(LocalDictionaryService service, LocalDictionaryState initial, ImeKind ime, DictionaryId? previousSelection)
    {
        this.service = service;
        this.initial = initial;
        this.previousSelection = previousSelection;
        targetIme = ime;
        InitializeComponent();
        Title = AppInfo.WindowTitle("辞書を追加");

        ModePicker.ItemsSource = new Option<Method>[]
        {
            new(Method.Empty, "空の辞書を作る"),
            new(Method.Text, "書き出しテキストを取り込む"),
            new(Method.Binary, "Microsoft IMEの .dic をコピーする")
        };
        ImePicker.ItemsSource = SourceImePicker.ItemsSource = new Option<ImeKind>[]
        {
            new(ImeKind.Microsoft, "Microsoft IME"),
            new(ImeKind.Google, "Google日本語入力")
        };
        SelectIme(ImePicker, ime);
        SelectIme(SourceImePicker, ime);
        ModePicker.SelectedIndex = 0;

        var google = initial.AvailableLocalPeers(ImeKind.Google);
        CopyPeerPicker.ItemsSource = new Option<DictionaryId?>[] { new(null, "同期しない") }.Concat(
            google.Select(item => new Option<DictionaryId?>(item.Id, DictionaryChoiceName(item, google)))).ToArray();
        CopyPeerPicker.SelectedIndex = 0;
        RefreshTargets();
        rendering = false;
        UpdateControls();
        Loaded += (_, _) => NameInput.Focus();
    }

    public LocalDictionaryState? Result { get; private set; }
    public DictionaryId? ResultDictionary { get; private set; }
    public string ResultMessage { get; private set; } = "";

    private Method SelectedMethod => (ModePicker.SelectedItem as Option<Method>)?.Value ?? Method.Empty;
    private DictionaryId? ExistingTarget => (TargetPicker.SelectedItem as Option<DictionaryId?>)?.Value;
    private bool SharesNewDictionary => SelectedMethod != Method.Binary &&
        (SelectedMethod == Method.Empty || ExistingTarget is null) && ShareNew.IsChecked == true;
    private DictionaryId? CopyPeer => (CopyPeerPicker.SelectedItem as Option<DictionaryId?>)?.Value;

    private static void SelectIme(ComboBox combo, ImeKind ime) =>
        combo.SelectedItem = combo.Items.OfType<Option<ImeKind>>().First(item => item.Value == ime);

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (rendering)
        {
            return;
        }

        rendering = true;
        try
        {
            SelectIme(ImePicker, SelectedMethod == Method.Binary ? ImeKind.Microsoft : targetIme);
        }
        finally
        {
            rendering = false;
        }
        InvalidatePreview();
    }

    private void TargetIme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || SelectedMethod == Method.Binary || ImePicker.SelectedItem is not Option<ImeKind> choice)
        {
            return;
        }

        targetIme = choice.Value;
        rendering = true;
        try
        {
            RefreshTargets();
        }
        finally
        {
            rendering = false;
        }
        InvalidatePreview();
    }

    private void RefreshTargets()
    {
        var target = initial.Dictionaries.Where(item => item.Id.Ime == targetIme && item.ExcludedEntryCount == 0)
            .OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        var options = new Option<DictionaryId?>[] { new(null, "新しい辞書") }
            .Concat(target.Select(item => new Option<DictionaryId?>(item.Id, DictionaryChoiceName(item, target))))
            .ToArray();
        TargetPicker.ItemsSource = options;
        TargetPicker.SelectedItem = options.FirstOrDefault(item => item.Value is not null && item.Value == previousSelection)
            ?? options[0];
    }

    private static string DictionaryChoiceName(ImeDictionary dictionary, IReadOnlyList<ImeDictionary> choices)
    {
        return choices.Count(item => item.Name == dictionary.Name) == 1
            ? dictionary.Name : $"{dictionary.Name}（{dictionary.Id.Value}）";
    }

    private void Draft_Changed(object sender, RoutedEventArgs e)
    {
        if (!rendering)
        {
            InvalidatePreview();
        }
    }

    private void InvalidatePreview()
    {
        importPreview = null;
        copyPreview = null;
        PreviewPanel.Visibility = Visibility.Collapsed;
        SetStatus("");
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool text = SelectedMethod == Method.Text;
        bool binary = SelectedMethod == Method.Binary;
        bool needsName = !text || ExistingTarget is null;
        ImePicker.IsEnabled = !binary;
        SourceFields.Visibility = VisibleWhen(text);
        FileFields.Visibility = VisibleWhen(text || binary);
        FileLabel.Content = binary ? "コピー元の .dic ファイル" : "書き出しテキストのファイル";
        TargetFields.Visibility = VisibleWhen(text);
        NameFields.Visibility = VisibleWhen(needsName);
        ShareNew.Visibility = VisibleWhen(!binary && needsName);
        CopyFields.Visibility = VisibleWhen(binary);
        CopyIncludeExisting.Visibility = VisibleWhen(CopyPeer is not null);
        Inputs.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;

        SubmitButton.Content = SelectedMethod switch
        {
            Method.Text when importPreview is null => "取り込み内容を確認",
            Method.Text => SharesNewDictionary ? "取り込んで同期" : "取り込む",
            Method.Binary => CopyPeer is not null && copyPreview is null ? "反映件数を確認" : "コピーを追加",
            _ => SharesNewDictionary ? "作成して同期" : "作成する"
        };
        SubmitButton.IsEnabled = !busy &&
            (!needsName || !string.IsNullOrWhiteSpace(NameInput.Text)) &&
            (!(text || binary) || !string.IsNullOrWhiteSpace(FileInput.Text)) &&
            (!text || importPreview is null || importPreview.Added > 0);
    }

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (busy || !SubmitButton.IsEnabled)
        {
            return;
        }

        busy = true;
        SetStatus("");
        UpdateControls();
        try
        {
            switch (SelectedMethod)
            {
                case Method.Empty:
                    await AddEmptyAsync();
                    break;
                case Method.Text:
                    await ImportAsync();
                    break;
                case Method.Binary:
                    await CopyAsync();
                    break;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (importPreview is not null || copyPreview is not null)
            {
                importPreview = null;
                copyPreview = null;
                PreviewPanel.Visibility = Visibility.Collapsed;
            }
            SetStatus(error.Message);
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
        if (Result is not null)
        {
            DialogResult = true;
        }
    }

    private async Task AddEmptyAsync()
    {
        string name = NameInput.Text.Trim();
        bool share = SharesNewDictionary;
        var next = await service.CreateDictionaryAsync(targetIme, name, share);
        Finish(next, FindNewDictionary(next, targetIme, name),
            share ? "同期辞書を作成しました" : "辞書を作成しました", share);
    }

    private async Task ImportAsync()
    {
        ImeKind sourceIme = ((Option<ImeKind>)SourceImePicker.SelectedItem).Value;
        string file = RequireFilePath();
        if (importPreview is null)
        {
            importPreview = await service.PreviewImportAsync(sourceIme, file, targetIme, ExistingTarget);
            ShowPreview(importPreview);
            return;
        }

        string? name = ExistingTarget is null ? NameInput.Text.Trim() : null;
        bool share = SharesNewDictionary;
        var result = await service.ImportDictionaryAsync(sourceIme, file, targetIme, ExistingTarget, name,
            share: share, expectedFingerprint: importPreview.Fingerprint);
        var id = ExistingTarget ?? FindNewDictionary(result.State, targetIme, name!);
        Finish(result.State, id, share ? $"同期辞書に{result.Preview.Added:N0}件を取り込みました"
            : $"{result.Preview.Added:N0}件を取り込みました", share);
    }

    private async Task CopyAsync()
    {
        string name = NameInput.Text.Trim();
        string path = RequireFilePath();
        bool include = CopyIncludeExisting.IsChecked == true;
        var peer = CopyPeer;
        if (peer is not null && copyPreview is null)
        {
            copyPreview = await service.PreviewCopyMicrosoftDictionaryAsync(path, name, peer, include);
            PreviewText.Text = $"Google日本語入力へ追加 {copyPreview.ToGoogle:N0}件　Microsoft IMEへ追加 {copyPreview.ToMicrosoft:N0}件";
            if (copyPreview.Skipped > 0)
            {
                PreviewText.Text += $"{Environment.NewLine}要確認・未対応 {copyPreview.Skipped:N0}件";
            }
            PreviewIssues.Visibility = Visibility.Collapsed;
            PreviewPanel.Visibility = Visibility.Visible;
            PreviewPanel.BringIntoView();
            return;
        }

        var next = await service.CopyMicrosoftDictionaryAsync(path, name, peer, include, copyPreview?.Fingerprint);
        Finish(next, FindNewDictionary(next, ImeKind.Microsoft, name), "Microsoft IMEの辞書にコピーを追加しました");
    }

    private DictionaryId? FindNewDictionary(LocalDictionaryState next, ImeKind ime, string name)
    {
        var matches = next.Dictionaries.Where(dictionary => dictionary.Id.Ime == ime && dictionary.Name == name).ToArray();
        return matches.FirstOrDefault(dictionary => initial.Dictionaries.All(item => item.Id != dictionary.Id))?.Id
            ?? matches.SingleOrDefault()?.Id;
    }

    private void Finish(LocalDictionaryState next, DictionaryId? id, string message, bool share = false)
    {
        if (id is null || !next.Dictionaries.Any(dictionary => dictionary.Id == id))
        {
            throw new InvalidOperationException(next.Messages.FirstOrDefault() ?? "取り込み先の辞書を確認できませんでした。");
        }

        Result = next;
        ResultDictionary = id;
        ResultMessage = share && !next.LocalSharedDictionaries.Contains(id)
            ? "辞書を作成しました。同期は反映待ちです"
            : message;
    }

    private void ShowPreview(DictionaryImportPreview preview)
    {
        PreviewText.Text = $"追加 {preview.Added:N0}件　重複 {preview.Duplicate:N0}件　取込不能 {preview.Rejected:N0}件";
        if (SharesNewDictionary)
        {
            PreviewText.Text += $"{Environment.NewLine}同名の辞書を両IMEに作成します。";
        }
        PreviewIssues.ItemsSource = preview.Issues.Select(issue => $"{issue.Line}行　{issue.Reason}").ToArray();
        PreviewIssues.Visibility = VisibleWhen(preview.Issues.Count > 0);
        PreviewPanel.Visibility = Visibility.Visible;
        PreviewPanel.BringIntoView();
    }

    private string RequireFilePath()
    {
        string path = FileInput.Text.Trim();
        if (path.Length > 1 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1];
        }
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("ファイルのフルパスを指定してください。");
        }
        return path;
    }

    private void File_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void File_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
        {
            FileInput.Text = paths[0];
        }
        e.Handled = true;
    }

    private void SetStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = VisibleWhen(text.Length != 0);
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = busy;

    private sealed record Option<T>(T Value, string Name);
}
