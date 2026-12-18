namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> CopyDictionaryWordsAsync(string[] args, bool move = false)
    {
        var options = new CliArguments(args, ["words", "confirm", "keep"]);
        options.RequireCount(2);
        var source = Dictionary(options[0]);
        var destination = Dictionary(options[1]);
        IReadOnlyList<DictionaryWord>? selection = null;
        if (options.Get("words") is { } ids)
        {
            var words = FindDictionary(await service.RefreshAsync(), source).Words.Distinct().ToDictionary(LocalDictionaryService.CopyWordId);
            selection = CopyIds(ids).Select(id => words.TryGetValue(id, out var word) ? word :
                throw new CliUsageException("元の辞書に該当する単語IDがありません。words list で確認してください。")).ToArray();
            if (selection.Distinct().Count() != selection.Count)
                throw new CliUsageException("--words に同じ単語IDを複数指定しています。");
        }
        if (options.Get("confirm") is not { } expected)
        {
            if (options.Has("keep"))
                throw new CliUsageException("--keep はプレビュー後に --confirm と一緒に使います。");
            var preview = await service.PreviewDictionaryCopyAsync(source, destination, selection);
            return new { applied = false, source = Key(source), destination = Key(destination), preview.Added,
                preview.Updated, preview.Unchanged, preview.Conflicts, preview.Skipped, preview.Consolidated, preview.AffectedDestinations,
                preview.CanMove, confirmation = move ? Fingerprint(new { move, preview.Fingerprint }) : preview.Fingerprint };
        }
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        if (options.Get("keep") is { } values)
        {
            foreach (var value in CopyIds(values))
            {
                var pair = value.Split('=');
                if (pair is not [var conflict, var option] || conflict.Length == 0 || option.Length == 0 ||
                    !choices.TryAdd(conflict, option))
                    throw new CliUsageException("--keep は差分ごとに「差分ID=候補ID」を1件指定し、複数件はカンマで区切ってください。");
            }
        }
        if (move)
        {
            var current = await service.PreviewDictionaryCopyAsync(source, destination, selection);
            if (expected != Fingerprint(new { move, current.Fingerprint }))
                throw new InvalidOperationException("移動内容が変わりました。再確認してください。");
            expected = current.Fingerprint;
        }
        var result = await service.ApplyDictionaryCopyAsync(source, destination, selection, expected, choices, move);
        return new { applied = true, source = Key(source), destination = Key(destination), summary = DictionarySummary(result, null) };
    }

    private static string[] CopyIds(string value)
    {
        var ids = value.Split(',', StringSplitOptions.TrimEntries);
        if (ids.Any(string.IsNullOrEmpty))
            throw new CliUsageException("カンマで区切った各IDを指定してください。");
        return ids;
    }
}
