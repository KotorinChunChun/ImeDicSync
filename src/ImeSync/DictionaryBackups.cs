using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal enum DictionaryBackupReason { Import, Deletion, SharingChanged, Copy, WordEdit }
internal sealed record DictionaryBackupSummary(Guid Id, DateTimeOffset SavedAt, DictionaryBackupReason Reason,
    DictionaryId Dictionary, string Name, int WordCount);
internal sealed record DictionaryBackupDiff(string Id, DictionaryWord Saved, DictionaryWord? Current, string? BlockedReason);
internal sealed record DictionaryBackupPreview(DictionaryBackupSummary Generation, DictionaryId Target,
    IReadOnlyList<DictionaryBackupDiff> Differences);
internal sealed record DictionaryBackupRestoreResult(int Restored, LocalDictionaryState State);
internal sealed record DictionaryBackupCleanupPreview(IReadOnlyList<DictionaryBackupSummary> Candidates, string Fingerprint);

internal sealed class DictionaryBackupStore(string stateDirectory)
{
    private readonly string directory = Path.Combine(Path.GetFullPath(stateDirectory), "DictionaryBackups");

    public void Save(DictionaryBackupReason reason, ImeDictionary model, Guid? operationId)
    {
        var id = operationId is null ? Guid.NewGuid() : new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Operation = operationId, model.Id, model.Identity, model.Name, reason,
            Words = model.Words.Select(word => JsonSerializer.Serialize(word)).Order(StringComparer.Ordinal)
        })).AsSpan(0, 16));
        var path = FilePath(id);
        if (File.Exists(path))
        {
            Read(id);
            return;
        }

        Directory.CreateDirectory(directory);
        var summary = new DictionaryBackupSummary(id, DateTimeOffset.UtcNow, reason, model.Id, model.Name, model.Words.Count);
        var generation = new Generation(summary, model.Identity, model.Words);
        AtomicFile.Write(path, stream => JsonSerializer.Serialize(stream, generation), overwrite: false);
    }

    public DictionaryBackupCleanupPreview PreviewCleanup(int keepWordEdits)
    {
        if (keepWordEdits is < 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(keepWordEdits), "世代数は0～1000で指定してください。");
        DictionaryBackupSummary[] candidates = keepWordEdits == 0 ? [] :
            ReadAll().Where(item => item.Summary.Reason == DictionaryBackupReason.WordEdit)
                .GroupBy(item => (item.Summary.Dictionary, item.Identity))
                .SelectMany(group => group.OrderByDescending(item => item.Summary.SavedAt)
                    .ThenBy(item => item.Summary.Id).Skip(keepWordEdits))
                .Select(item => item.Summary).OrderByDescending(item => item.SavedAt).ThenBy(item => item.Id).ToArray();
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { KeepWordEdits = keepWordEdits, Candidates = candidates })));
        return new(candidates, fingerprint);
    }

    public int Cleanup(int keepWordEdits, string fingerprint)
    {
        var current = PreviewCleanup(keepWordEdits);
        if (!string.Equals(current.Fingerprint, fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("バックアップの整理対象が変わりました。確認し直してください。");
        foreach (var item in current.Candidates) File.Delete(FilePath(item.Id));
        return current.Candidates.Count;
    }

    public void SavePendingDeletion(Guid operationId, IReadOnlyList<DictionaryUpdate> updates)
    {
        var folder = Path.Combine(directory, "PendingEdits");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{operationId:N}.json");
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new { Operation = operationId, Updates = updates });
        if (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(snapshot))
                throw new InvalidDataException("未確認の変更の退避記録を検証できません。");
            return;
        }
        AtomicFile.Write(path, stream => stream.Write(snapshot), overwrite: false);
    }

    public IReadOnlyList<DictionaryBackupSummary> List(DictionaryId? dictionary) =>
        ReadAll().Select(item => item.Summary).Where(item => dictionary is null || item.Dictionary == dictionary)
            .OrderByDescending(item => item.SavedAt).ThenBy(item => item.Id).ToArray();

    private IEnumerable<Generation> ReadAll()
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id))
            {
                yield return Read(id);
            }
        }

    }

    public Generation Read(Guid id)
    {
        try
        {
            using var stream = File.OpenRead(FilePath(id));
            var generation = JsonSerializer.Deserialize<Generation>(stream);
            if (generation?.Summary is not { } summary || summary.Id != id || summary.Dictionary is null ||
                string.IsNullOrEmpty(summary.Dictionary.Value) || !Enum.IsDefined(summary.Dictionary.Ime) ||
                !Enum.IsDefined(summary.Reason) || summary.Name is null || generation.Words is null ||
                generation.Identity is null || generation.Words.Count != summary.WordCount ||
                generation.Words.Any(word => word is null || word.Reading is null || word.Surface is null ||
                    word.Comment is null || word.Variant is null))
            {
                throw new InvalidDataException("辞書バックアップの形式を確認できません。");
            }
            return generation;
        }
        catch (Exception error) when (error is JsonException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("指定した辞書バックアップを読み込めません。", error);
        }
    }

    private string FilePath(Guid id) => Path.Combine(directory, $"{id:N}.json");

    internal sealed record Generation(DictionaryBackupSummary Summary, string Identity, IReadOnlyList<DictionaryWord> Words);
}

internal sealed partial class LocalDictionaryService
{
    private readonly DictionaryBackupStore backups;

    public Task<IReadOnlyList<DictionaryBackupSummary>> ListDictionaryBackupsAsync(DictionaryId? dictionary = null) =>
        Run(() => backups.List(dictionary));

    public Task<DictionaryBackupCleanupPreview> PreviewDictionaryBackupCleanupAsync(int keepWordEdits) =>
        Run(() => backups.PreviewCleanup(keepWordEdits));

    public Task<int> CleanupDictionaryBackupsAsync(int keepWordEdits, string fingerprint) =>
        Run(() => backups.Cleanup(keepWordEdits, fingerprint));

    public Task<DictionaryBackupPreview> PreviewDictionaryRestoreAsync(Guid generation, DictionaryId target) => Run(() =>
    {
        var view = ReadDictionaries();
        return BuildRestorePreview(backups.Read(generation), RequireModel(view, target), view, store.Read());
    });

    public Task<DictionaryBackupRestoreResult> RestoreDictionaryBackupAsync(Guid generation, DictionaryId target,
        IReadOnlyCollection<string> selectedDifferences) => Run(() =>
    {
        var requested = selectedDifferences.ToHashSet(StringComparer.Ordinal);
        if (requested.Count == 0 || requested.Count != selectedDifferences.Count)
        {
            throw new ArgumentException("復元する差分を重複せずに指定してください。");
        }

        var profile = store.Read();
        EnsureWordEditAllowed(profile, target);
        var view = ReadDictionaries();
        var model = RequireModel(view, target);
        var preview = BuildRestorePreview(backups.Read(generation), model, view, profile);
        var selected = preview.Differences.Where(difference => requested.Contains(difference.Id)).ToArray();
        if (selected.Length != requested.Count || selected.Any(difference => difference.BlockedReason is not null))
        {
            throw new InvalidOperationException("対象語が変更されたか保留中です。復元する差分を確認し直してください。");
        }
        var state = ApplyWordEdits(profile, view, model, selected.Select(item => new WordChange(item.Current, item.Saved)).ToArray());
        var current = state.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == model.Id && dictionary.Identity == model.Identity);
        if (current is null || current.ExcludedEntryCount != 0)
        {
            return new DictionaryBackupRestoreResult(0, state);
        }
        var currentWords = current.Words.ToHashSet();
        return new DictionaryBackupRestoreResult(selected.Count(item => currentWords.Contains(item.Saved)), state);
    });

    private DictionaryBackupPreview BuildRestorePreview(DictionaryBackupStore.Generation generation,
        ImeDictionary model, DictionaryView view, SyncProfile profile)
    {
        var summary = generation.Summary;
        if (summary.Dictionary.Ime != model.Id.Ime)
        {
            throw new ArgumentException("元の辞書と同じIMEから復元先を選んでください。");
        }
        if (summary.Dictionary == model.Id && generation.Identity != model.Identity)
        {
            throw new InvalidOperationException("同じIDに別の辞書が登録されています。別の復元先を選んでください。");
        }
        RequireCompleteDictionary(model);

        var savedByKey = generation.Words.Select(word => DictionaryWordFormat.ForWrite(model.Id.Ime, word)).ToLookup(WordKey.Of);
        var currentByKey = model.Words.ToLookup(WordKey.Of);
        // The Microsoft provider keys words by reading, surface and part of speech, regardless of the variant.
        var microsoftByKey = model.Id.Ime == ImeKind.Microsoft
            ? model.Words.ToLookup(word => (word.Reading, word.Surface, word.PartOfSpeech)) : null;
        var conflicts = new LocalSyncPlan(profile, view.Dictionaries).Conflicts
            .Where(conflict => conflict.Link.Google == model.Id || conflict.Link.Microsoft == model.Id)
            .SelectMany(conflict => model.Id.Ime == ImeKind.Microsoft
                ? new[] { conflict.Original.Microsoft, conflict.Microsoft }
                : new[] { conflict.Original.Google, conflict.Google })
            .OfType<DictionaryWord>().Select(WordKey.Of).ToHashSet();
        var parts = providers[model.Id.Ime].GetPartsOfSpeech().Select(part => part.Code).ToHashSet();
        var differences = new List<DictionaryBackupDiff>();
        foreach (var group in savedByKey)
        {
            var current = currentByKey[group.Key].ToArray();
            bool ambiguous = group.Count() != 1 || current.Length > 1 || microsoftByKey is not null &&
                microsoftByKey[(group.Key.Reading, group.Key.Surface, group.Key.PartOfSpeech)].Count() != current.Length;
            foreach (var saved in group.Distinct())
            {
                var previous = current.Length == 1 ? current[0] : null;
                if (!ambiguous && saved == previous)
                {
                    continue;
                }
                var change = new WordChange(previous, saved);
                string? reason = ambiguous ? "同じ識別情報の登録語が複数あります。" : conflicts.Contains(group.Key)
                    ? "同期の競合を先に解決してください。" : RestoreWriteIssue(model.Id, change, parts);
                string id = Hash(JsonSerializer.SerializeToUtf8Bytes(new { summary.Id, Target = model.Id, model.Identity, change }));
                differences.Add(new DictionaryBackupDiff(id, saved, previous, reason));
            }
        }
        return new DictionaryBackupPreview(summary, model.Id, differences);
    }

    private static string? RestoreWriteIssue(DictionaryId id, WordChange change, IReadOnlySet<uint> parts)
    {
        var word = change.After!;
        if (!parts.Contains(word.PartOfSpeech) || id.Ime == ImeKind.Microsoft && word.Variant.Length != 0)
        {
            return "このIMEで登録できない品詞または辞書属性です。";
        }
        if (id.Ime == ImeKind.Google && new[] { word.Reading, word.Surface, word.Comment, word.Variant }.Any(field =>
            field.IndexOfAny(['\0', '\t', '\r', '\n']) >= 0 || Encoding.UTF8.GetByteCount(field) > 300))
        {
            return "Google辞書の各項目はUTF-8で300バイト以内とし、改行・タブを含めないでください。";
        }
        try
        {
            ValidateChange(id, change);
            return null;
        }
        catch (ArgumentException error)
        {
            return error.Message;
        }
    }

    private void SaveDictionaryBackups(DictionaryBackupReason reason, IEnumerable<ImeDictionary> dictionaries, Guid? operationId = null)
    {
        var models = dictionaries.DistinctBy(model => model.Id).ToArray();
        foreach (var model in models)
        {
            RequireCompleteDictionary(model);
        }
        foreach (var model in models)
        {
            backups.Save(reason, model, operationId);

        }
    }
}
