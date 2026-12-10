using System.IO;
using System.Text.Json;

namespace ImeSync;

internal sealed partial class MicrosoftDictionaryProvider
{
    private const string ManagedIdPrefix = "imesync-";
    private readonly string managedFile;
    private readonly string managedDirectory;
    private readonly string catalogMirror;

    public MicrosoftDictionaryProvider(string? stateDirectory = null)
    {
        string directory = Path.GetFullPath(stateDirectory ?? AppInfo.DefaultStateDirectory());
        managedFile = Path.Combine(directory, "microsoft-dictionaries.json");
        managedDirectory = Path.Combine(directory, "microsoft-dictionaries");
        catalogMirror = Path.Combine(Path.TrimEndingDirectorySeparator(directory) + "-recovery", "microsoft-catalog.json");
    }

    public void EnsureDictionary(DictionaryId id, string name) => EnsureManagedDictionary(id, name, copy: false);

    private void EnsureManagedDictionary(DictionaryId id, string name, bool copy)
    {
        RequireManagedId(id);
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
        {
            throw new ArgumentException("辞書名を入力してください。", nameof(name));
        }

        var state = ReadManagedState();
        var existing = state.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id.Value);
        if (existing is null)
        {
            InstallNativeDictionary(id.Value, copy);
            var entry = new ManagedDictionary(id.Value, name, []) { Native = true };
            WriteManagedState(state with { Dictionaries = [.. state.Dictionaries, entry] });
            if (File.Exists(RemovedEntry(id.Value))) File.Delete(RemovedEntry(id.Value));
        }
        else if (existing.Name != name || (copy && !existing.Native))
        {
            throw new InvalidOperationException("同じIDで異なる名前のMicrosoft IME管理辞書が存在します。");
        }
    }

    public void DeleteDictionary(DictionaryId id)
    {
        RequireManagedId(id);
        var state = ReadManagedState();
        var existing = state.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id.Value);
        if (existing is { Native: true })
        {
            DeleteNativeFiles(NativePath(existing.Id));
        }
        var remaining = state.Dictionaries.Where(dictionary => dictionary.Id != id.Value).ToArray();
        if (remaining.Length != state.Dictionaries.Length)
        {
            // IME can put a recently opened .dic back on disk when a later
            // dictionary is created. Its mere presence cannot undo a deletion.
            string marker = RemovedEntry(id.Value);
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            AtomicFile.WriteAllBytes(marker, []);
            WriteManagedState(state with { Dictionaries = remaining });
        }
    }

    public bool SynchronizeDictionaryProjection(IReadOnlyList<LinkState> links, IReadOnlyList<ImeDictionary> dictionaries,
        IReadOnlyList<PreservedCandidate> preserved)
    {
        var state = ReadManagedState();
        var (sharedWords, complete) = SharedExternalWords(links, dictionaries);
        var desiredByKey = state.Dictionaries.SelectMany(ReadManagedWords)
            .Concat(sharedWords).Where(ValidSavedWord).ToLookup(WordKey.Of);
        if (desiredByKey.Count == 0 && state.Projections.Length == 0)
        {
            return complete;
        }

        // The conversion kernel uses the active user dictionary. Keep these writes out of the
        // ordinary dictionary's sync view and leave native words we did not add untouched.
        var current = ReadNativeDefault();
        string identity = Identity(current.Path);
        if (identity.Length == 0)
        {
            throw new IOException("Microsoft IMEの変換に使うユーザー辞書を特定できません。");
        }

        var (changes, projections) = PlanDictionaryProjection(state.Projections, identity, current.Words,
            preserved.Count == 0 ? desiredByKey : desiredByKey.SelectMany(group => group)
                .Concat(preserved.Where(item => item.Identity == identity && current.Words.Contains(item.Word) &&
                    state.Projections.Any(projection => projection.Identity == identity &&
                        (projection.Before == item.Word || projection.After == item.Word)))
                    .Select(item => item.Word)).ToLookup(WordKey.Of), complete);

        // Persist the before/after values first. Each verified live result can be recovered
        // separately if the process stops partway through the native writes.
        if (!projections.SequenceEqual(state.Projections))
        {
            state = state with { Projections = projections };
            WriteManagedState(state);
        }
        if (changes.Count > 0)
        {
            ApplyNative(null, changes, identity);
            var appliedKeys = changes.Select(change => WordKey.Of((change.After ?? change.Before)!)).ToHashSet();
            bool WasApplied(Projection projection) => projection.Identity == identity && appliedKeys.Contains(projection.Key);
            WriteManagedState(state with
            {
                Projections = projections.Where(projection => !WasApplied(projection) || projection.After is not null)
                    .Select(projection => WasApplied(projection) ? projection with { Before = null } : projection)
                    .ToArray()
            });
        }
        return complete;
    }

    /// <summary>
    /// Whether the app has placed the word into the user dictionary that conversion uses.
    /// This says nothing about ranking: the IME decides whether and where the candidate appears.
    /// </summary>
    internal string CandidateRegistration(DictionaryWord word)
    {
        var current = ReadNativeDefault();
        return CandidateRegistration(ReadManagedState().Projections, Identity(current.Path), current.Words, word);
    }

    internal static string CandidateRegistration(IReadOnlyList<Projection> projections, string identity,
        IReadOnlyList<DictionaryWord> current, DictionaryWord word)
    {
        var key = WordKey.Of(word);
        var present = current.Where(item => WordKey.Of(item) == key).ToArray();
        var projection = identity.Length == 0 ? null
            : projections.SingleOrDefault(item => item.Identity == identity && item.Key == key);
        return projection switch
        {
            { After: { } after } => present.Contains(after) ? "registered" : "pending",
            { After: null } => present.Length > 0 ? "pending-removal" : "absent",
            null => present.Length > 0 ? "native" : "absent"
        };
    }

    internal static (IReadOnlyList<DictionaryWord> Words, bool Complete) SharedExternalWords(
        IReadOnlyList<LinkState> links, IReadOnlyList<ImeDictionary> dictionaries)
    {
        var shared = links.Where(link => link.Link.Microsoft.Ime == ImeKind.Microsoft &&
            link.Link.Microsoft != DefaultId && !IsManagedId(link.Link.Microsoft.Value)).ToArray();
        if (shared.Length == 0)
        {
            return ([], true);
        }

        var available = dictionaries.Where(dictionary => dictionary.ExcludedEntryCount == 0)
            .ToDictionary(dictionary => (dictionary.Id, dictionary.Identity));
        var sources = new HashSet<DictionaryId>();
        var words = new List<DictionaryWord>();
        bool complete = true;
        foreach (var link in shared)
        {
            if (!available.TryGetValue((link.Link.Microsoft, link.MicrosoftIdentity), out var source) ||
                !available.ContainsKey((link.Link.Google, link.GoogleIdentity)))
            {
                complete = false;
                continue;
            }

            if (sources.Add(source.Id))
            {
                words.AddRange(source.Words);
            }
        }
        return (words, complete);
    }

    internal static (IReadOnlyList<WordChange> Changes, Projection[] Projections) PlanDictionaryProjection(
        IReadOnlyList<Projection> previous, string identity, IReadOnlyList<DictionaryWord> current,
        ILookup<WordKey, DictionaryWord> desiredByKey, bool complete = true)
    {
        var owned = OwnedWords(previous, identity, current);
        var present = current.Select(WordKey.Of).ToHashSet();
        var projections = new List<Projection>();
        var changes = new List<WordChange>();

        foreach (var key in desiredByKey.Select(group => group.Key).Concat(owned.Keys).Distinct())
        {
            var before = owned.GetValueOrDefault(key);
            if (before is null ? present.Contains(key) : !complete)
            {
                continue;
            }

            var candidates = desiredByKey[key];
            var after = before is not null && candidates.Contains(before) ? before : candidates.FirstOrDefault();
            if (before != after)
            {
                changes.Add(new(before, after));
                projections.Add(new(identity, before, after));
            }
            else if (after is not null)
            {
                projections.Add(new(identity, null, after));
            }
        }

        // When a source could not be read, only known new words can be added. Keep the
        // earlier journal intact for every other key until a complete snapshot is available.
        var plannedKeys = projections.Select(projection => projection.Key).ToHashSet();
        var retained = previous.Where(projection => projection.Identity != identity ||
            (!complete && !plannedKeys.Contains(projection.Key)));
        return (changes, [.. retained, .. projections]);
    }


    private static (IReadOnlyList<DictionaryWord> Words, string? Path) ReadNativeDefault() =>
        WithDictionary(null, (dictionary, path) => (ReadWords(dictionary), path));

    private static bool IsManagedId(string value) =>
        value.StartsWith(ManagedIdPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(value.AsSpan(ManagedIdPrefix.Length), "N", out var guid) &&
        value == ManagedIdPrefix + guid.ToString("N");

    private void RequireManagedId(DictionaryId id)
    {
        if (id.Ime != Kind || !IsManagedId(id.Value))
        {
            throw new ArgumentException("ImeDicSyncが作成したMicrosoft IMEの辞書を指定してください。", nameof(id));
        }
    }

    private void ApplyManaged(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity)
    {
        if (expectedIdentity is not null && expectedIdentity != id.Value)
        {
            throw ConcurrentChange();
        }

        var state = ReadManagedState();
        var existing = state.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id.Value)
            ?? throw new InvalidOperationException("選択した Microsoft IME の管理辞書を開けません。");
        if (existing.Native)
        {
            string path = NativePath(existing.Id);
            ApplyNative(path, changes, Identity(path));
            return;
        }

        var words = existing.Words.ToList();
        var operations = new List<(Registration, DictionaryWord)>();
        foreach (var change in changes)
        {
            PlanChange(words, operations, change);
        }
        if (!words.SequenceEqual(existing.Words))
        {
            var updated = existing with { Words = words.ToArray() };
            WriteManagedState(state with
            {
                Dictionaries = state.Dictionaries.Select(dictionary => dictionary == existing ? updated : dictionary).ToArray()
            });
        }
    }

    private void ApplyDefault(IReadOnlyList<WordChange> changes, string? expectedIdentity)
    {
        var state = ReadManagedState();
        if (state.Projections.Length == 0)
        {
            ApplyNative(null, changes, expectedIdentity);
            return;
        }

        var current = ReadNativeDefault();
        CheckIdentity(current.Path, expectedIdentity);
        string identity = Identity(current.Path);
        var owned = OwnedWords(state.Projections, identity, current.Words);
        var nativeChanges = new List<WordChange>();
        HashSet<WordKey> transferred = [];
        foreach (var change in changes)
        {
            var before = change.Before;
            if (before is not null && owned.ContainsKey(WordKey.Of(before)))
            {
                before = null;
            }
            var after = change.After is { } requested ? DictionaryWordFormat.ForWrite(Kind, requested) : null;
            if (after is not null && owned.Remove(WordKey.Of(after), out var projected))
            {
                // A registration in the ordinary dictionary takes over this entry, so a
                // later deletion of the managed dictionary cannot remove the user's word.
                if (before is not null)
                {
                    nativeChanges.Add(new(before, null));
                }
                nativeChanges.Add(new(projected, after));
                transferred.Add(WordKey.Of(after));
            }
            else if (before is not null || after is not null)
            {
                nativeChanges.Add(new(before, after));
            }
        }

        if (nativeChanges.Count > 0)
        {
            ApplyNative(null, nativeChanges, identity);
        }
        if (transferred.Count > 0)
        {
            WriteManagedState(state with
            {
                Projections = state.Projections.Where(projection => projection.Identity != identity ||
                    !transferred.Contains(projection.Key)).ToArray()
            });
        }
    }

    private static Dictionary<WordKey, DictionaryWord> OwnedWords(IReadOnlyList<Projection> projections, string identity,
        IReadOnlyList<DictionaryWord> words)
    {
        Dictionary<WordKey, DictionaryWord> owned = [];
        var matchesForIdentity = projections.Where(projection => projection.Identity == identity).ToArray();
        if (matchesForIdentity.Length == 0)
        {
            return owned;
        }

        var observed = words.ToLookup(WordKey.Of);
        foreach (var projection in matchesForIdentity)
        {
            var matches = observed[projection.Key].Take(2).ToArray();
            if (matches.Length == 1 && (matches[0] == projection.Before || matches[0] == projection.After))
            {
                owned.Add(projection.Key, matches[0]);
            }
        }
        return owned;
    }

    private ManagedState ReadManagedState()
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(managedFile);
        }
        catch (FileNotFoundException)
        {
            return new([], []);
        }
        catch (DirectoryNotFoundException)
        {
            return new([], []);
        }

        return ParseManagedState(data);
    }

    private static ManagedState ParseManagedState(byte[] data)
    {
        try
        {
            var state = JsonSerializer.Deserialize<ManagedState>(data);
            if (state?.Dictionaries is null || state.Projections is null ||
                state.Dictionaries.Any(dictionary => !ValidManagedDictionary(dictionary)) ||
                state.Dictionaries.DistinctBy(dictionary => dictionary.Id).Count() != state.Dictionaries.Length ||
                state.Projections.Any(projection => !ValidProjection(projection)) ||
                state.Projections.DistinctBy(projection => (projection.Identity, projection.Key)).Count() != state.Projections.Length)
            {
                throw new InvalidDataException("Microsoft IMEの管理辞書ファイルの形式を確認できません。");
            }
            return state;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Microsoft IMEの管理辞書ファイルを読み込めません。", error);
        }
    }

    private static bool ValidManagedDictionary(ManagedDictionary? dictionary) =>
        dictionary?.Id is not null && IsManagedId(dictionary.Id) && !string.IsNullOrWhiteSpace(dictionary.Name) &&
        dictionary.Words is not null && dictionary.Words.All(ValidSavedWord) &&
        dictionary.Words.DistinctBy(WordKey.Of).Count() == dictionary.Words.Length;

    private static bool ValidProjection(Projection? projection) =>
        projection is not null && !string.IsNullOrEmpty(projection.Identity) &&
        (projection.Before is not null || projection.After is not null) &&
        (projection.Before is null || ValidSavedWord(projection.Before)) &&
        (projection.After is null || ValidSavedWord(projection.After)) &&
        (projection.Before is null || projection.After is null ||
            WordKey.Of(projection.Before) == WordKey.Of(projection.After));

    private static bool ValidSavedWord(DictionaryWord? word) =>
        word is not null && !string.IsNullOrWhiteSpace(word.Reading) && !string.IsNullOrWhiteSpace(word.Surface) &&
        word.Comment is not null && word.Variant == "";

    private void WriteManagedState(ManagedState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(managedFile)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        SaveCatalogMirror(bytes);
        AtomicFile.WriteAllBytes(managedFile, bytes);
    }

    private void SaveCatalogMirror(byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(catalogMirror)!);
        AtomicFile.WriteAllBytes(catalogMirror, bytes);
    }

    private string RemovedEntry(string id) =>
        Path.Combine(Path.GetDirectoryName(catalogMirror)!, "removed-microsoft-dictionaries", id);

    internal byte[]? CaptureCatalog()
    {
        if (!File.Exists(managedFile)) return null;
        byte[] bytes = File.ReadAllBytes(managedFile);
        var current = ParseManagedState(bytes);
        if (!File.Exists(catalogMirror)) SaveCatalogMirror(bytes);
        else
        {
            var mirrorBytes = File.ReadAllBytes(catalogMirror);
            if (!mirrorBytes.AsSpan().SequenceEqual(bytes))
            {
                // Keep the evidence for an accidentally blanked catalog while
                // native files with these IDs still exist.
                ManagedState? mirror = null;
                try { mirror = ParseManagedState(mirrorBytes); }
                catch (InvalidDataException) { }
                if (mirror is null || current.Dictionaries.Length != 0 || !mirror.Dictionaries.Any(item => item.Native && File.Exists(NativePath(item.Id))))
                    SaveCatalogMirror(bytes);
            }
        }
        return bytes;
    }

    internal byte[]? PlanCatalogRepair(byte[]? saved, IReadOnlyDictionary<string, ImeSync.ManagedDictionary> knownManaged)
    {
        ManagedState? active = null;
        try { if (File.Exists(managedFile)) active = ReadManagedState(); }
        catch (InvalidDataException) { }
        // A readable current catalog always owns its entries. An empty catalog can
        // be rebuilt only for native files corroborated by the last catalog.
        if (active is { Dictionaries.Length: > 0 }) return null;
        ManagedState? latest = null;
        try { if (File.Exists(catalogMirror)) latest = ParseManagedState(File.ReadAllBytes(catalogMirror)); }
        catch (InvalidDataException) { }
        var candidate = latest ?? (saved is null ? null : ParseManagedState(saved));
        var entries = new List<ManagedDictionary>();
        if (Directory.Exists(managedDirectory))
        {
            if ((File.GetAttributes(managedDirectory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Microsoft管理辞書フォルダーの実体を確認できません。");
            // Earlier releases archived the dictionary before attempting removal.
            // Without a current catalog, a leftover file cannot establish that
            // the user wants a dictionary marked for deletion reconnected.
            var previousRemovals = latest is null
                ? new DictionaryBackupStore(Path.GetDirectoryName(managedFile)!).List(null)
                    .Where(backup => backup.Reason == DictionaryBackupReason.Deletion && backup.Dictionary.Ime == Kind)
                    .Select(backup => backup.Dictionary.Value).ToHashSet()
                : [];
            foreach (string path in Directory.EnumerateFiles(managedDirectory, ManagedIdPrefix + "*.dic"))
            {
                string id = Path.GetFileNameWithoutExtension(path);
                if (!IsManagedId(id) || previousRemovals.Contains(id) || File.Exists(RemovedEntry(id)) ||
                    (latest is not null && !latest.Dictionaries.Any(item => item.Id == id && item.Native))) continue;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Microsoft管理辞書の実体を確認できません。");
                ReadNativeUserDictionary(path);
                var header = candidate?.Dictionaries.SingleOrDefault(item => item.Id == id && item.Native);
                string name = header?.Name ?? knownManaged.GetValueOrDefault(id)?.Name ?? id;
                entries.Add(new ManagedDictionary(id, name, []) { Native = true });
            }
        }
        // Only the current mirror may restore words stored solely in legacy
        // JSON. Older generations cannot prove they were not since deleted.
        if (active is null && latest is not null)
            entries.AddRange(latest.Dictionaries.Where(item => !item.Native && !File.Exists(RemovedEntry(item.Id)) &&
                entries.All(native => native.Id != item.Id)));
        if (active is not null && entries.Count == 0) return null;
        if (entries.Count == 0 && latest is null && !File.Exists(managedFile)) return null;
        var projections = active?.Projections ?? latest?.Projections ?? [];
        return JsonSerializer.SerializeToUtf8Bytes(new ManagedState(entries.ToArray(), projections));
    }

    internal IReadOnlyList<PreservedCandidate> CandidatesToPreserve(byte[]? repairedCatalog)
    {
        var source = repairedCatalog is null ? ReadManagedState() : ParseManagedState(repairedCatalog);
        if (source.Projections.Length == 0) return [];
        var managed = source.Dictionaries.SelectMany(ReadManagedWords).ToHashSet();
        return source.Projections.SelectMany(item => new[] { item.Before, item.After }.OfType<DictionaryWord>()
            .Where(word => !managed.Contains(word)).Select(word => new PreservedCandidate(item.Identity, word))).Distinct().ToArray();
    }

    internal IReadOnlyList<ImeSync.ManagedDictionary> ManagedOwnership(byte[]? repairedCatalog)
    {
        var state = repairedCatalog is null ? ReadManagedState() : ParseManagedState(repairedCatalog);
        return state.Dictionaries.Select(item => new ImeSync.ManagedDictionary(new DictionaryId(Kind, item.Id),
            Guid.ParseExact(item.Id.AsSpan(ManagedIdPrefix.Length), "N"), item.Name)).ToArray();
    }

    private sealed record ManagedDictionary(string Id, string Name, DictionaryWord[] Words)
    {
        public bool Native { get; init; }
    }
    internal sealed record Projection(string Identity, DictionaryWord? Before, DictionaryWord? After)
    {
        internal WordKey Key => WordKey.Of((After ?? Before)!);
    }
    private sealed record ManagedState(ManagedDictionary[] Dictionaries, Projection[] Projections);
}
