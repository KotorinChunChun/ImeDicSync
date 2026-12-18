namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> SearchWordsAsync(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(1);
        var query = DictionarySearch.Normalize(options[0].Trim());
        if (query.Length == 0) throw new CliUsageException("検索文字列を入力してください。");
        var state = await service.RefreshAsync();
        return new { matches = state.Dictionaries.SelectMany(dictionary => dictionary.Words
            .Where(word => DictionarySearch.Matches(word, "", query))
            .Select(word => new { dictionary = Key(dictionary.Id), dictionary.Name, word, wordId = LocalDictionaryService.CopyWordId(word) })),
            state.Messages };
    }

    private async Task<object> BatchWordsAsync(string[] args)
    {
        var options = new CliArguments(args, ["pos", "confirm"], ["delete"]);
        options.RequireCount(2);
        bool delete = options.Has("delete");
        if (delete == options.Has("pos")) throw new CliUsageException("--delete または --pos を指定してください。");
        var model = FindDictionary(await service.RefreshAsync(), Dictionary(options[0]));
        var ids = CopyIds(options[1]);
        if (ids.Distinct().Count() != ids.Length) throw new CliUsageException("単語IDを重複せずに指定してください。");
        var words = model.Words.Distinct().ToDictionary(LocalDictionaryService.CopyWordId);
        var changes = ids.Select(id => words.TryGetValue(id, out var word) ? word :
            throw new CliUsageException("辞書に指定した単語が見つかりません。")).Select(word =>
            new WordChange(word, delete ? null : word with { PartOfSpeech = Part(options.Get("pos")!) }))
            .Where(change => change.Before != change.After).ToArray();
        var confirmation = Fingerprint(new { model.Id, model.Identity, changes });
        if (options.Get("confirm") is not { } supplied) return new { applied = false, changes, confirmation };
        if (supplied != confirmation) throw new InvalidOperationException("一括変更をプレビューし直してください。");
        if (changes.Length == 0) return new { applied = false, changes };
        return DictionarySummary(await service.EditWordsAsync(model.Id, model.Identity, changes), null);
    }
}
