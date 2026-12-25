using System.Text;

namespace ImeSync;

internal static class DictionarySearch
{
    public static string Normalize(string value)
    {
        try { value = value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return value; }
        return new string(value.Select(character => character is >= 'ァ' and <= 'ヶ' or 'ヽ' or 'ヾ'
            ? (char)(character - 0x60) : character).ToArray());
    }

    public static bool Matches(DictionaryWord word, string part, string query) =>
        query.Length == 0 || new[] { word.Reading, word.Surface, word.Comment, part }
            .Any(value => Normalize(value).Contains(query, StringComparison.OrdinalIgnoreCase));
}

internal sealed partial class LocalDictionaryService
{
    public Task<LocalDictionaryState> EditWordsAsync(DictionaryId id, string identity, IReadOnlyList<WordChange> changes) =>
        Run(() => EditWords(id, identity, changes));

    private LocalDictionaryState EditWords(DictionaryId id, string identity, IReadOnlyList<WordChange> changes)
    {
        var profile = store.Read();
        EnsureWordEditAllowed(profile, id);
        var view = ReadDictionaries();
        var model = RequireModel(view, id);
        RequireCompleteDictionary(model);
        if (model.Identity != identity || changes.Count == 0)
            throw new InvalidOperationException("対象辞書または単語が変わりました。");
        var existing = model.Words.ToHashSet();
        foreach (var change in changes)
        {
            if (change.Before is { } before && !existing.Remove(before))
                throw new InvalidOperationException("対象語が変わりました。辞書を確認し直してください。");
        }
        var keys = existing.Select(WordKey.Of).ToHashSet();
        foreach (var after in changes.Select(change => change.After).OfType<DictionaryWord>())
            if (!keys.Add(WordKey.Of(after))) throw new InvalidOperationException("同じよみ・単語・品詞がすでに登録されています。");

        SaveDictionaryBackups(DictionaryBackupReason.WordEdit, [model]);
        var result = ApplyWordEdits(profile, view, model, changes, explicitUserEdit: true);
        var saved = result.Dictionaries.FirstOrDefault(item => item.Id == id && item.Identity == identity);
        var words = saved?.Words.ToHashSet();
        if (saved is null || saved.ExcludedEntryCount != 0 || changes.Any(change =>
                change.After is { } after && !words!.Contains(after) || change.Before is { } before && before != change.After &&
                !changes.Any(other => other.After == before) && words!.Contains(before)))
            throw new InvalidOperationException("書き込み結果を確認できません。同期状況とバックアップを確認してください。");
        return result;
    }
}
