using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed record DictionaryImportIssue(int Line, string Reason, bool Duplicate = false);
internal sealed record DictionaryImportPreview(int Added, int Duplicate, int Rejected, IReadOnlyList<DictionaryImportIssue> Issues)
{
    public string Fingerprint { get; init; } = "";
}
internal sealed record DictionaryImportResult(LocalDictionaryState State, DictionaryImportPreview Preview);
internal interface IStandaloneDictionaryRemovalProvider
{
    bool CanRemoveStandaloneDictionary(DictionaryId id);
    void RemoveStandaloneDictionary(DictionaryId id, Guid operationId);
}
internal sealed record DictionaryCopyPreview(int ToGoogle, int ToMicrosoft, int Skipped, string Fingerprint);
internal sealed record DictionaryCopySource(IReadOnlyList<DictionaryWord> Words, string Digest);

internal interface IMicrosoftDictionaryFiles
{
    string? GetDictionaryPath(DictionaryId id);
    DictionaryCopySource ReadDictionaryCopy(string source, DictionaryId? stage = null);
    void DiscardDictionaryCopy(DictionaryId id);
    void EnsureDictionaryCopy(DictionaryId id, string name);
}

internal sealed partial class LocalDictionaryService
{
    public Task<LocalDictionaryState> CreateSharedDictionaryAsync(ImeKind ime, string name) =>
        CreateDictionaryAsync(ime, name, share: true);

    public Task<LocalDictionaryState> CreateDictionaryAsync(ImeKind ime, string name, bool share) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = share ? ReadLifecycleDictionaries() : ReadLifecycleDictionaries(ime);
        return share ? StartDictionaryOperation(profile, PlanCreate(profile, view, ime, name, share))
            : CreateStandaloneDictionary(profile, view, ime, name);
    });

    private LocalDictionaryState CreateStandaloneDictionary(SyncProfile profile, DictionaryView view,
        ImeKind ime, string name) => StartDictionaryOperation(profile, PlanCreate(profile, view, ime, name, share: false));

    public Task<DictionaryImportPreview> PreviewImportAsync(ImeKind sourceIme, string file, ImeKind targetIme,
        DictionaryId? target) => Run(() =>
    {
        var model = FindImportTarget(ReadLifecycleDictionaries(targetIme), targetIme, target);
        return ReadImport(sourceIme, file, targetIme, model).Preview;
    });

    public Task<DictionaryImportResult> ImportDictionaryAsync(ImeKind sourceIme, string file, ImeKind targetIme,
        DictionaryId? target, string? newName, bool share = false, string? expectedFingerprint = null) => Run(() =>
    {
        if (target is not null && (newName is not null || share))
        {
            throw new ArgumentException("既存辞書への取り込みと新規辞書の作成を同時に指定できません。");
        }
        var profile = ReadSettledProfile();
        var view = share ? ReadLifecycleDictionaries() : ReadLifecycleDictionaries(targetIme);
        var model = FindImportTarget(view, targetIme, target);
        var import = ReadImport(sourceIme, file, targetIme, model);
        if (expectedFingerprint is not null && expectedFingerprint != import.Preview.Fingerprint)
        {
            throw new InvalidOperationException("取込ファイルまたは辞書が変更されました。取り込み内容をもう一度確認してください。");
        }
        if (import.Words.Count == 0)
        {
            return new DictionaryImportResult(ToState(ReadDictionaries(), profile), import.Preview);
        }
        var operation = model is null
            ? PlanCreate(profile, view, targetIme, newName ?? "", share, allowExisting: false)!
            : new DictionaryLifecycleOperation(false, new ManagedDictionary(model.Id, Guid.Empty, model.Name), null)
            {
                ImportIntoExisting = true,
                ExpectedIdentity = model.Identity
            };
        var state = StartDictionaryOperation(profile, operation with { ImportedWords = import.Words });
        return new DictionaryImportResult(state, import.Preview);
    });

    public Task<string?> GetMicrosoftDictionaryPathAsync(DictionaryId id) => Run(() =>
        id.Ime == ImeKind.Microsoft ? MicrosoftFiles().GetDictionaryPath(id) : null);

    public Task<DictionaryCopyPreview> PreviewCopyMicrosoftDictionaryAsync(string source, string name,
        DictionaryId google, bool includeExisting) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = ReadLifecycleDictionaries();
        var operation = PlanMicrosoftCopy(profile, view, name, google, includeExisting);
        return PreviewMicrosoftCopy(profile, view, source, operation, MicrosoftFiles().ReadDictionaryCopy(source));
    });

    public Task<LocalDictionaryState> CopyMicrosoftDictionaryAsync(string source, string name, DictionaryId? google,
        bool includeExisting = false, string? expectedFingerprint = null) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = google is null ? ReadLifecycleDictionaries(ImeKind.Microsoft) : ReadLifecycleDictionaries();
        var operation = PlanMicrosoftCopy(profile, view, name, google, includeExisting);
        var files = MicrosoftFiles();
        var staged = files.ReadDictionaryCopy(source, operation.First.Id);
        if (expectedFingerprint is not null)
        {
            try
            {
                var preview = PreviewMicrosoftCopy(profile, view, source, operation, staged);
                if (preview.Fingerprint != expectedFingerprint)
                {
                    throw new InvalidOperationException("コピー元または同期先が変わりました。反映件数をもう一度確認してください。");
                }
            }
            catch
            {
                files.DiscardDictionaryCopy(operation.First.Id);
                throw;
            }
        }
        return StartDictionaryOperation(profile, operation);
    });

    private DictionaryLifecycleOperation PlanMicrosoftCopy(SyncProfile profile, DictionaryView view,
        string name, DictionaryId? google, bool includeExisting)
    {
        if (google is not null)
        {
            if (google.Ime != ImeKind.Google)
            {
                throw new ArgumentException("同期先にはGoogle日本語入力の辞書を指定してください。");
            }
            RequireCompleteDictionary(RequireModel(view, google));
            if (profile.Links.Any(item => item.Link.Google == google))
            {
                throw new InvalidOperationException("このGoogle辞書には同期先が設定されています。同期設定で変更してください。");
            }
        }
        return PlanCreate(profile, view, ImeKind.Microsoft, name, share: false, allowExisting: false)! with
        {
            CopyMicrosoft = true,
            ExistingGoogle = google,
            IncludeExisting = includeExisting
        };
    }

    private static DictionaryCopyPreview PreviewMicrosoftCopy(SyncProfile profile, DictionaryView view,
        string source, DictionaryLifecycleOperation operation, DictionaryCopySource copy)
    {
        var google = operation.ExistingGoogle
            ?? throw new ArgumentException("同期先にはGoogle日本語入力の辞書を指定してください。");
        var googleModel = RequireModel(view, google);
        var id = operation.First.Id;
        var proposed = new ImeDictionary(id, operation.First.Name, copy.Words, id.Value);
        var previewView = new DictionaryView([.. view.Dictionaries, proposed], view.Messages);
        var proposedProfile = ChangeLink(profile, previewView, google, id, operation.IncludeExisting);
        var selected = proposedProfile.Links.Single(item => item.Link.Google == google);
        var plan = new LocalSyncPlan(proposedProfile with { Links = [selected] }, previewView.Dictionaries).Preview;
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Path = Path.GetFullPath(source),
            copy.Digest,
            operation.First.Name,
            operation.IncludeExisting,
            Google = googleModel
        })));
        return new DictionaryCopyPreview(plan.ToGoogle, plan.ToMicrosoft, plan.Skipped, fingerprint);
    }

    public Task<IReadOnlyList<DictionaryDeleteTarget>> PreviewDeleteDictionaryAsync(DictionaryId id,
        bool includeLinkedCompanion = true) => Run(() =>
    {
        var profile = store.Read();
        var (_, targets) = PlanDelete(profile, id, includeLinkedCompanion);
        return targets;
    });

    public Task<LocalDictionaryState> DeleteSharedDictionaryAsync(DictionaryId id) =>
        DeleteDictionaryAsync(id, includeLinkedCompanion: true);

    public Task<LocalDictionaryState> DeleteDictionaryAsync(DictionaryId id, bool includeLinkedCompanion = true,
        IReadOnlyList<DictionaryDeleteTarget>? expected = null) => Run(() =>
    {
        var profile = store.Read();
        var (operation, targets) = PlanDelete(profile, id, includeLinkedCompanion);
        if (profile.Pending is not null && expected is null)
            throw new InvalidOperationException("未確認の変更を退避して削除するには、削除対象を先に確認してください。");
        if (expected is not null && !targets.Select(item => (item.Id, item.Fingerprint))
            .SequenceEqual(expected.Select(item => (item.Id, item.Fingerprint))))
        {
            throw new InvalidOperationException("削除対象か登録語の件数が変わりました。削除する辞書をもう一度確認してください。");
        }
        return StartDictionaryOperation(profile, operation);
    });

    private DictionaryLifecycleOperation? PlanCreate(SyncProfile profile, DictionaryView view, ImeKind ime,
        string name, bool share, bool allowExisting = true)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 300)
        {
            throw new ArgumentException("辞書名は空欄と制御文字を避け、UTF-8で300バイト以内にしてください。");
        }

        var matching = profile.ManagedDictionaries.FirstOrDefault(dictionary => dictionary.Id.Ime == ime && dictionary.Name == name);
        if (allowExisting && matching is not null &&
            view.Dictionaries.Any(dictionary => dictionary.Id == matching.Id && dictionary.Name == name))
        {
            var companion = profile.ManagedDictionaries.FirstOrDefault(dictionary =>
                dictionary.Group == matching.Group && dictionary.Id != matching.Id);
            if (!share && companion is null ||
                share && companion is not null &&
                view.Dictionaries.Any(dictionary => dictionary.Id == companion.Id && dictionary.Name == name) &&
                profile.Links.Any(item => HasMembers(item.Link, matching.Id, companion.Id)))
            {
                return null;
            }
        }
        if (view.Dictionaries.Any(dictionary => (dictionary.Id.Ime == ime || share) && dictionary.Name == name))
        {
            throw new InvalidOperationException("同名の辞書があります。別の名前を指定してください。");
        }

        var group = Guid.NewGuid();
        ManagedDictionary CreateMember(ImeKind kind)
        {
            var id = kind == ImeKind.Microsoft ? new DictionaryId(kind, $"imesync-{group:N}") : NewGoogleId(view.Dictionaries);
            LifecycleProvider(id);
            return new ManagedDictionary(id, group, name);
        }
        return new DictionaryLifecycleOperation(false, CreateMember(ime),
            share ? CreateMember(ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft) : null);
    }

    private (DictionaryLifecycleOperation Operation, IReadOnlyList<DictionaryDeleteTarget> Targets) PlanDelete(
        SyncProfile profile, DictionaryId id, bool includeLinkedCompanion)
    {

        if (profile.DictionaryOperation is not null)
            throw new InvalidOperationException("辞書の作成・削除が進行中です。完了後に確認してください。");
        var managed = profile.ManagedDictionaries.SingleOrDefault(member => member.Id == id);
        var companion = includeLinkedCompanion && managed is not null
            ? profile.ManagedDictionaries.SingleOrDefault(member => member.Group == managed.Group && member.Id != id)
            : null;
        if (companion is not null && !profile.Links.Any(item => HasMembers(item.Link, id, companion.Id)))
        {
            companion = null;
        }

        var pending = profile.Pending;
        if (pending is not null && (pending.Updates.Count == 0 || pending.ReplanOnRetry ||
            pending.DecisionGuards.Count > 0 || pending.Updates.Any(update => update.Id != id && update.Id != companion?.Id) ||
            !JsonSerializer.SerializeToUtf8Bytes(pending.NextLinks).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(profile.Links)) ||
            !pending.NextRetained.SequenceEqual(profile.Retained)))
        {
            throw new InvalidOperationException("ほかの辞書や同期設定に関わる変更が保留中です。「操作」の「保留を確認」で対象を確認してください。");
        }

        var view = companion is null ? ReadLifecycleDictionaries(id.Ime) : ReadLifecycleDictionaries();
        var selected = RequireModel(view, id);
        RequireCompleteDictionary(selected);
        if (managed is null)
        {
            if (providers[id.Ime] is not IStandaloneDictionaryRemovalProvider native || !native.CanRemoveStandaloneDictionary(id))
            {
                throw new InvalidOperationException("既定辞書やWindowsに登録済みの辞書は、ImeDicSyncから削除できません。");
            }
            var standalone = new ManagedDictionary(id, Guid.NewGuid(), selected.Name);
            var preview = DescribeDeleteTarget(selected);
            return (new DictionaryLifecycleOperation(true, standalone, null)
                { RemoveStandalone = true, SingleDeleteTarget = preview },
                [WithPendingChanges(preview, pending)]);
        }

        var targets = new List<DictionaryDeleteTarget>();
        ManagedDictionary[] members = companion is null ? [managed] : [managed, companion];
        foreach (var target in members)
        {
            LifecycleProvider(target.Id);
            var model = RequireModel(view, target.Id);
            RequireCompleteDictionary(model);
            targets.Add(WithPendingChanges(DescribeDeleteTarget(model), pending));
        }
        var operation = new DictionaryLifecycleOperation(true, managed, companion);
        if (pending is not null && companion is null)
            operation = operation with { SingleDeleteTarget = DescribeDeleteTarget(selected) };
        return (operation, targets);
    }

    private static DictionaryDeleteTarget WithPendingChanges(DictionaryDeleteTarget target, PendingSync? pending)
    {
        var updates = pending?.Updates.Where(update => update.Id == target.Id).ToArray();
        if (updates is null || updates.Length == 0)
            return target;
        return target with
        {
            PendingChangeCount = updates.Sum(update => update.Changes.Count),
            Fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(new { target.Fingerprint, Updates = updates }))
        };
    }

    private static DictionaryDeleteTarget DescribeDeleteTarget(ImeDictionary dictionary)
    {
        var words = dictionary.Words.Select(word => JsonSerializer.Serialize(word)).Order(StringComparer.Ordinal).ToArray();
        // An unmanaged Microsoft dictionary has a Windows path as its ID.
        string name = dictionary.Id.Ime == ImeKind.Microsoft && Path.IsPathFullyQualified(dictionary.Id.Value)
            ? dictionary.Name.ToUpperInvariant() : dictionary.Name;
        return new DictionaryDeleteTarget(dictionary.Id, dictionary.Name, words.Length)
        {
            Fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(new { Name = name, dictionary.Identity, Words = words }))
        };
    }


    private LocalDictionaryState StartDictionaryOperation(SyncProfile profile, DictionaryLifecycleOperation? operation)
    {
        if (operation is null)
        {
            return Synchronize(profile);
        }
        if (operation.Delete || operation.ImportedWords.Count > 0)
        {
            operation = operation with { BackupOperationId = Guid.NewGuid() };
        }
        profile = profile with { DictionaryOperation = operation };
        store.Write(profile);
        return Synchronize(ApplyDictionaryOperation(profile));
    }

    private SyncProfile ApplyDictionaryOperation(SyncProfile profile)
    {
        var operation = profile.DictionaryOperation!;
        if (operation.NewPeerSync is { } intent) return ApplyNewPeerCreation(profile, operation.First, intent);
        ManagedDictionary[] targets = operation.Other is { } other ? [operation.First, other] : [operation.First];
        var kinds = targets.Select(item => item.Id.Ime)
            .Concat(operation.ExistingGoogle is null ? [] : new[] { ImeKind.Google }).Distinct().ToArray();

        if (operation.Delete)
        {
            var ids = targets.Select(item => item.Id).ToHashSet();
            var before = ReadLifecycleDictionaries(kinds);
            // A locked native dictionary may be edited before the queued deletion can run.
            if (operation.SingleDeleteTarget is { } expected)
            {
                var source = before.Dictionaries
                    .SingleOrDefault(item => item.Id == operation.First.Id);
                if (source is not null && (source.ExcludedEntryCount != 0 || DescribeDeleteTarget(source).Fingerprint != expected.Fingerprint))
                {
                    store.Write(profile with { DictionaryOperation = null });
                    throw new InvalidOperationException("削除する辞書の内容が変わったため中止しました。対象を確認し直してください。");
                }
            }
            SaveDictionaryBackups(DictionaryBackupReason.Deletion, before.Dictionaries.Where(item => ids.Contains(item.Id)),
                operation.BackupOperationId);

            if (profile.Pending is { } pending)
                backups.SavePendingDeletion(operation.BackupOperationId!.Value, pending.Updates);

            foreach (var target in targets.OrderByDescending(item => item.Id.Ime == ImeKind.Google))
            {
                if (operation.RemoveStandalone)
                {
                    if (providers[target.Id.Ime] is not IStandaloneDictionaryRemovalProvider native)
                        throw new InvalidOperationException("追加辞書の削除機能を使用できません。");
                    native.RemoveStandaloneDictionary(target.Id, target.Group);
                }
                else
                {
                    LifecycleProvider(target.Id).DeleteDictionary(target.Id);
                }
            }
            var view = ReadLifecycleDictionaries(kinds);
            if (view.Dictionaries.Any(dictionary => ids.Contains(dictionary.Id)))
            {
                throw new InvalidOperationException("再読込時に削除した辞書が残っていました。");
            }
            cloud.RemoveLocalDictionaryBindings(ids);
            foreach (var link in profile.Links.Where(item => ids.Contains(item.Link.Google) || ids.Contains(item.Link.Microsoft)))
            {
                profile = ChangeLink(profile, view, link.Link.Google, null, includeExisting: false);
            }
            profile = profile with
            {
                Pending = null,
                EditHints = profile.EditHints.Where(item => !ids.Contains(item.Id)).ToArray(),
                Retained = profile.Retained.Where(item => !ids.Contains(item.PreviousLink.Microsoft) && !ids.Contains(item.PreviousLink.Google)).ToArray(),
                ManagedDictionaries = profile.ManagedDictionaries.Where(item => !ids.Contains(item.Id)).ToArray()
            };
        }
        else
        {
            if (!operation.ImportIntoExisting)
            {
                foreach (var target in targets)
                {
                    if (operation.CopyMicrosoft && target.Id == operation.First.Id)
                    {
                        MicrosoftFiles().EnsureDictionaryCopy(target.Id, target.Name);
                    }
                    else
                    {
                        LifecycleProvider(target.Id).EnsureDictionary(target.Id, target.Name);
                    }
                }
            }
            var view = ReadLifecycleDictionaries(kinds);
            if (operation.ImportedWords.Count > 0)
            {
                ApplyImportWords(view, operation);
                view = ReadLifecycleDictionaries(kinds);
            }
            if (operation.Other is not null)
            {
                var google = targets.Single(item => item.Id.Ime == ImeKind.Google);
                var microsoft = targets.Single(item => item.Id.Ime == ImeKind.Microsoft);
                profile = ChangeLink(profile, view, google.Id, microsoft.Id, includeExisting: true);
            }
            if (operation.ExistingGoogle is { } existingGoogle)
            {
                profile = ChangeLink(profile, view, existingGoogle, operation.First.Id, operation.IncludeExisting);
            }
            if (!operation.ImportIntoExisting)
            {
                profile = profile with { ManagedDictionaries = [.. profile.ManagedDictionaries, .. targets] };
            }
        }
        profile = profile with { DictionaryOperation = null };
        store.Write(profile);
        return profile;
    }

    private void ApplyImportWords(DictionaryView view, DictionaryLifecycleOperation operation)
    {
        var model = RequireModel(view, operation.First.Id);
        RequireCompleteDictionary(model);
        if (operation.ExpectedIdentity is { } expected && model.Identity != expected)
        {
            throw new InvalidOperationException("取り込み先の辞書が切り替わりました。元の辞書を有効にしてから再試行してください。");
        }
        var existing = model.Words.Select(WordKey.Of).ToHashSet();
        var changes = operation.ImportedWords.Where(word => existing.Add(WordKey.Of(word)))
            .Select(word => new WordChange(null, word)).ToArray();
        if (changes.Length > 0)
        {
            SaveDictionaryBackups(DictionaryBackupReason.Import, [model], operation.BackupOperationId);
            providers[model.Id.Ime].Apply(model.Id, changes, model.Identity);
        }
    }

    private static ImeDictionary? FindImportTarget(DictionaryView view, ImeKind targetIme, DictionaryId? target)
    {
        if (target is null)
        {
            return null;
        }
        if (target.Ime != targetIme)
        {
            throw new ArgumentException("取り込み先のIMEと辞書を一致させてください。");
        }
        var model = RequireModel(view, target);
        RequireCompleteDictionary(model);
        return model;
    }

    private ImportPlan ReadImport(ImeKind sourceIme, string file, ImeKind targetIme, ImeDictionary? model)
    {
        string path = Path.GetFullPath(file);
        string contents = ReadExportText(path);
        var sourceParts = providers[sourceIme].GetPartsOfSpeech().GroupBy(part => part.Name)
            .ToDictionary(group => group.Key, group => group.Select(part => part.Code).Distinct().ToArray());
        var targetParts = providers[targetIme].GetPartsOfSpeech().Select(part => part.Code).ToHashSet();
        var existing = model is null ? new HashSet<WordKey>() : model.Words.Select(WordKey.Of).ToHashSet();
        var words = new List<DictionaryWord>();
        var issues = new List<DictionaryImportIssue>();
        using var lines = new StringReader(contents);
        int lineNumber = 0;
        while (lines.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line) || line[0] == (sourceIme == ImeKind.Microsoft ? '!' : '#'))
            {
                continue;
            }
            try
            {
                string[] fields = line.Split('\t');
                if (fields.Length is < 3 or > 4)
                {
                    throw new ArgumentException("よみ・単語・品詞の3列と、任意のコメント1列をタブで区切ってください。");
                }
                uint code = ReadImportPart(fields[2].Trim(), sourceIme, targetIme, sourceParts, targetParts);
                var word = DictionaryWordFormat.ForWrite(targetIme,
                    new DictionaryWord(fields[0], fields[1], code, fields.Length == 4 ? fields[3] : ""));
                ValidateChange(model?.Id ?? new DictionaryId(targetIme, ""), new WordChange(null, word));
                if (!existing.Add(WordKey.Of(word)))
                {
                    issues.Add(new DictionaryImportIssue(lineNumber, "同じよみ・単語・品詞があるため先の登録を保持します。", Duplicate: true));
                    continue;
                }
                words.Add(word);
            }
            catch (ArgumentException error)
            {
                issues.Add(new DictionaryImportIssue(lineNumber, error.Message));
            }
        }
        int duplicates = issues.Count(issue => issue.Duplicate);
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Path = path,
            File = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contents))),
            Source = sourceIme,
            Target = targetIme,
            Dictionary = model?.Id,
            Identity = model?.Identity,
            Words = words,
            Issues = issues
        })));
        return new ImportPlan(words, new DictionaryImportPreview(words.Count, duplicates, issues.Count - duplicates, issues)
        {
            Fingerprint = fingerprint
        });
    }

    private static uint ReadImportPart(string name, ImeKind source, ImeKind target,
        IReadOnlyDictionary<string, uint[]> sourceParts, IReadOnlySet<uint> targetParts)
    {
        if (!sourceParts.TryGetValue(name, out uint[]? sourceCodes) || sourceCodes.Length != 1)
        {
            throw new ArgumentException("書き出し元のIMEの品詞として判別できません。");
        }
        uint code = sourceCodes[0];
        if (source != target)
        {
            var mapped = LocalSyncPlan.CommonParts.SingleOrDefault(pair =>
                code == (source == ImeKind.Microsoft ? pair.Microsoft : pair.Google));
            if (mapped == default)
            {
                throw new ArgumentException("対象のIMEで使える品詞に変換できません。");
            }
            code = target == ImeKind.Microsoft ? mapped.Microsoft : mapped.Google;
        }
        if (!targetParts.Contains(code))
        {
            throw new ArgumentException("対象のIMEが対応していない品詞です。");
        }
        return code;
    }

    internal static string ReadExportText(string path)
    {
        const int maxBytes = 64 * 1024 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
        {
            throw new InvalidDataException("辞書の書き出しファイルは64 MiB以内にしてください。");
        }
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        ReadOnlySpan<byte> bytes = data;
        var utf8 = new UTF8Encoding(false, true);
        try
        {
            if (bytes.StartsWith(new byte[] { 0xff, 0xfe }))
            {
                return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
            }
            if (bytes.StartsWith(new byte[] { 0xfe, 0xff }))
            {
                return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);
            }
            if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
            {
                return utf8.GetString(bytes[3..]);
            }
            try
            {
                return utf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback).GetString(bytes);
            }
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("書き出しファイルの文字コードを読み取れません。UTF-8、UTF-16またはShift_JISで保存してください。", error);
        }
    }

    private DictionaryView ReadLifecycleDictionaries(params ImeKind[] kinds)
    {
        if (kinds.Length == 0)
        {
            kinds = [ImeKind.Microsoft, ImeKind.Google];
        }
        var view = new DictionaryView([], []);
        foreach (var kind in kinds)
        {
            view.Dictionaries.AddRange(providers[kind].Read());
        }
        return view;
    }

    private IDictionaryLifecycleProvider LifecycleProvider(DictionaryId id) =>
        providers[id.Ime] as IDictionaryLifecycleProvider
        ?? throw new InvalidOperationException("選択したIMEの追加辞書を管理できません。");

    private IMicrosoftDictionaryFiles MicrosoftFiles() =>
        providers[ImeKind.Microsoft] as IMicrosoftDictionaryFiles
        ?? throw new InvalidOperationException("Microsoft IMEのユーザー辞書ファイルを利用できません。");

    private static bool HasMembers(DictionaryLink link, DictionaryId first, DictionaryId other) =>
        (link.Google == first && link.Microsoft == other) || (link.Google == other && link.Microsoft == first);

    private static DictionaryId NewGoogleId(IReadOnlyList<ImeDictionary> dictionaries)
    {
        DictionaryId id;
        ulong value;
        do
        {
            value = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
            id = new DictionaryId(ImeKind.Google, value.ToString(CultureInfo.InvariantCulture));
        } while (value == 0 || dictionaries.Any(dictionary => dictionary.Id == id));
        return id;
    }

    private sealed record ImportPlan(IReadOnlyList<DictionaryWord> Words, DictionaryImportPreview Preview);
}
