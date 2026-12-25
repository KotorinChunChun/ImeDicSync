using System.Globalization;
using System.IO;

namespace ImeSync;

/// <summary>Mozc keeps its words in the same file format as Google Japanese Input, in its own folder.</summary>
internal sealed class MozcDictionary : IExternalIme
{
    private readonly GoogleDictionaryProvider provider;
    private readonly bool isolated;

    public MozcDictionary(string stateDirectory, string? databasePath = null)
    {
        isolated = databasePath is not null;
        provider = new GoogleDictionaryProvider(Path.Combine(stateDirectory, "Mozc"), databasePath, MozcProduct.Mozc);
    }

    public ExternalImeKind Kind => ExternalImeKind.Mozc;
    public string Name => "Mozc";
    public bool WritesDirectly => true;
    public bool ImportsWords => true;
    public bool HoldsDeletions => false;

    public ExternalImeStatus GetStatus()
    {
        if (isolated) return new(true);
        var tool = provider.GetToolState();
        return new(tool.Found, tool.Version, tool is { Found: true, WriteAllowed: false });
    }

    public void Approve(string version) => Named(() => provider.ApproveInstalledVersion(version));
    public uint? Transfer(uint part) => part is >= 1 and <= 44 ? part : null;
    public bool Accepts(ExternalWord word) => word.Reading.Length <= 100 && word.Surface.Length <= 100;

    public ExternalRead? Read(string target, string? stamp) => Named(() =>
    {
        // A previous change may have been saved without Mozc having loaded it.
        if (!isolated && provider.HasPendingReload) provider.Reload();
        return new ExternalRead(Find(target) is { } found
            ? found.Words.Select(word => new ExternalWord(word.Reading, word.Surface, word.PartOfSpeech, word.Comment)).ToArray() : [], [], "");
    });

    public void Apply(string target, IReadOnlyList<ExternalWord> add, IReadOnlyList<ExternalWord> remove) => Named(() =>
    {
        var found = Find(target);
        var id = found?.Id;
        if (id is null)
        {
            var used = provider.Read().Select(item => item.Id.Value).ToHashSet();
            do id = new(ImeKind.Google, ((ulong)Random.Shared.NextInt64(1, long.MaxValue)).ToString(CultureInfo.InvariantCulture));
            while (used.Contains(id.Value));
            provider.EnsureDictionary(id, target);
        }
        var removals = remove.Select(ExternalKey.Of).ToHashSet();
        var changes = (found?.Words ?? []).Where(word => removals.Contains(
                ExternalKey.Of(new(word.Reading, word.Surface, word.PartOfSpeech)))).Select(word => new WordChange(word, null))
            .Concat(add.Select(word => new WordChange(null, new DictionaryWord(word.Reading, word.Surface, word.Part, word.Comment)))).ToArray();
        if (changes.Length > 0) provider.Apply(id, changes);
        if (!isolated) provider.Reload();
        return true;
    });

    private ImeDictionary? Find(string target)
    {
        var matches = provider.Read().Where(item => item.Name == target).ToArray();
        if (matches.Length > 1) throw new InvalidOperationException($"Mozcに同じ名前の辞書「{target}」が複数あります。");
        if (matches is [{ ExcludedEntryCount: > 0 }])
            throw new InvalidOperationException($"Mozcの辞書「{target}」に、よみまたは表記が空の項目があります。");
        return matches.FirstOrDefault();
    }

    private static T Named<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException or InvalidDataException)
        {
            // The shared code describes the product it was written for.
            throw new InvalidOperationException(error.Message.Replace("Google日本語入力", "Mozc").Replace("Google", "Mozc"), error);
        }
    }
}
