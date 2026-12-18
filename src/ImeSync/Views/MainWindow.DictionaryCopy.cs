using System.Windows;

namespace ImeSync;

internal partial class MainWindow
{
    private DictionaryWord[] SelectedWords() =>
        WordList.SelectedItems.OfType<WordRow>().Select(row => row.Word).ToArray();

    private async void CopyWords_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { ExcludedEntryCount: 0 } source) return;
        var selection = SelectedWords();
        await RunActionAsync("コピー先を読み込んでいます…", async () =>
        {
            var snapshot = await service.RefreshAsync();
            if (!snapshot.Dictionaries.Any(item => item.Id == source.Id && item.Identity == source.Identity))
                throw new InvalidOperationException("コピー元の辞書が変わりました。再読込してください。");

            var window = new DictionaryCopyWindow(service, source, selection, snapshot.Dictionaries, parts) { Owner = this };
            ShowDictionaryDialog(window);
            if (window.Result is null) return null;
            await RenderStateAsync(window.Result);
            return window.Moved ? "単語を移動しました" : "コピーが完了しました";
        });
    }
}
