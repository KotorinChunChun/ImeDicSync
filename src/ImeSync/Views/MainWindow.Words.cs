using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class MainWindow
{
    private (ImeDictionary Dictionary, IReadOnlyList<WordChange> Reverse)? lastWordEdit;
    private (DictionaryId Id, DictionaryWord Word)? revealWord;
    private string? revealSearch;

    private bool HasUnsavedWordInput()
    {
        if (editingWord is not { } value)
            return ReadingInput.Text.Length + SurfaceInput.Text.Length + CommentInput.Text.Length > 0;
        return ReadingInput.Text != value.Reading || SurfaceInput.Text != value.Surface ||
            CommentInput.Text != value.Comment || (PartInput.SelectedItem as PartOfSpeech)?.Code != value.PartOfSpeech;
    }

    private void RememberWordEdit(ImeDictionary dictionary, IReadOnlyList<WordChange> changes) =>
        lastWordEdit = (dictionary, changes.Reverse().Select(item => new WordChange(item.After, item.Before)).ToArray());

    private void OfferReveal(DictionaryId id, DictionaryWord word, string buttonText = "登録した単語を表示")
    {
        revealWord = (id, word);
        revealSearch = null;
        RevealWordButton.Content = buttonText;
        if (SelectWordRow(word)) RevealWordButton.Visibility = Visibility.Collapsed;
        else RevealWordButton.Visibility = Visibility.Visible;
    }

    private bool SelectWordRow(DictionaryWord word)
    {
        if (WordList.Items.OfType<WordRow>().FirstOrDefault(row => row.Word == word) is not { } row) return false;
        WordList.SelectedItems.Clear();
        WordList.SelectedItem = row;
        WordList.ScrollIntoView(row);
        return true;
    }

    private void RevealWord_Click(object sender, RoutedEventArgs e)
    {
        if (revealWord is not { } item || selected?.Id != item.Id) return;
        if (revealSearch is { } search)
        {
            SearchInput.Text = search;
            revealSearch = null;
            RevealWordButton.Content = "登録した単語を表示";
            return;
        }
        revealSearch = SearchInput.Text;
        SearchInput.Clear();
        SelectWordRow(item.Word);
        RevealWordButton.Content = "検索条件を戻す";
    }

    private async void UndoWord_Click(object sender, RoutedEventArgs e)
    {
        if (lastWordEdit is not { } undo) return;
        await RunActionAsync("取り消しを確認しています…", async () =>
        {
            string summary = $"{ImeName(undo.Dictionary.Id.Ime)}「{undo.Dictionary.Name}」の直前の変更 {undo.Reverse.Count:N0}件を取り消します。同期先にも反映されます。";
            if (!await ShowConfirmationAsync("単語の変更を取り消す", summary, "取り消す")) return null;
            await RenderStateAsync(await service.EditWordsAsync(undo.Dictionary.Id, undo.Dictionary.Identity, undo.Reverse));
            lastWordEdit = null;
            return "単語の変更を取り消しました";
        });
    }

    private async void BulkPart_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } dictionary || SelectedWords() is not { Length: > 0 } words) return;
        var picker = new ComboBox
        {
            ItemsSource = parts.GetValueOrDefault(dictionary.Id.Ime), DisplayMemberPath = "Name", SelectedIndex = 0,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        var accept = new Button { Content = "品詞を変更", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(8, 4, 8, 4) };
        var dialog = new Window { Owner = this, Title = AppInfo.WindowTitle("品詞を一括変更"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 460, SizeToContent = SizeToContent.Height, ShowInTaskbar = false, Content = panel };
        panel.Children.Add(new TextBlock { Text = $"{ImeName(dictionary.Id.Ime)}「{dictionary.Name}」の選択語 {words.Length:N0} 件。変更は同期先にも反映されます。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(picker);
        panel.Children.Add(accept);
        accept.Click += (_, _) => { if (picker.SelectedItem is PartOfSpeech) dialog.DialogResult = true; };
        if (ShowDictionaryDialog(dialog) != true || picker.SelectedItem is not PartOfSpeech part) return;
        var changes = words.Where(word => word.PartOfSpeech != part.Code).Select(word => new WordChange(word, word with { PartOfSpeech = part.Code })).ToArray();
        if (changes.Length == 0) return;
        await RunActionAsync("品詞を変更しています…", async () =>
        {
            await RenderStateAsync(await service.EditWordsAsync(dictionary.Id, dictionary.Identity, changes));
            RememberWordEdit(dictionary, changes);
            return $"{changes.Length:N0}語の品詞を変更しました";
        });
    }

    private void SearchAll_Click(object sender, RoutedEventArgs e)
    {
        var window = new DictionarySearchWindow(state.Dictionaries, parts, SearchInput.Text) { Owner = this };
        if (ShowDictionaryDialog(window) != true || window.Selected is not { } result) return;
        SaveDictionaryDraft();
        selectedByIme[result.Dictionary.Id.Ime] = result.Dictionary.Id;
        ImeTabs.SelectedItem = result.Dictionary.Id.Ime == ImeKind.Microsoft ? MicrosoftTab : GoogleTab;
        RenderImeDictionaries();
        if (!SelectWordRow(result.Word))
        {
            SearchInput.Clear();
            if (!SelectWordRow(result.Word)) { SetStatus("単語が変更されました。再検索してください"); return; }
        }
        switch (window.Action)
        {
            case "edit": Edit_Click(window, e); break;
            case "copy": CopyWords_Click(window, e); break;
            case "delete": Delete_Click(window, e); break;
        }
    }
}
