using System.Text;

namespace ImeSync;

internal enum ImeKind { Microsoft, Google }
internal sealed record DictionaryId(ImeKind Ime, string Value);
internal sealed record DictionaryWord(string Reading, string Surface, uint PartOfSpeech, string Comment = "", string Variant = "");

internal static class DictionaryWordFormat
{
    private const char FirstHalfWidthKana = '\uFF61';
    private const char LastHalfWidthKana = '\uFF9F';
    private const string FullWidthKana = "。「」、・ヲァィゥェォャュョッーアイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワン゛゜";

    public static DictionaryWord ForWrite(ImeKind kind, DictionaryWord word)
    {
        if (kind != ImeKind.Microsoft)
        {
            return word;
        }

        var reading = word.Reading;
        if (!reading.Any(character => character is >= ' ' and <= '~' or >= FirstHalfWidthKana and <= LastHalfWidthKana))
        {
            return word;
        }

        // Microsoft IME converts the width of the reading during RegisterWord.
        // Its Japanese punctuation and kana mappings differ from Unicode normalization.
        var saved = new StringBuilder(reading.Length);
        for (int index = 0; index < reading.Length; index++)
        {
            char character = reading[index];
            if (character is >= FirstHalfWidthKana and <= LastHalfWidthKana)
            {
                char kana = FullWidthKana[character - FirstHalfWidthKana];
                if (index + 1 < reading.Length && CombineKana(character, reading[index + 1], kana) is char combined)
                {
                    saved.Append(combined);
                    index++;
                }
                else
                {
                    saved.Append(kana);
                }
            }
            else
            {
                saved.Append(character switch
                {
                    ' ' => '\u3000',
                    '"' => '\u201D',
                    '\'' => '\u2019',
                    '\\' => '\uFFE5',
                    '\u0060' => '\u2018',
                    >= '!' and <= '~' => (char)(character + 0xFEE0),
                    _ => character
                });
            }
        }

        return word with { Reading = saved.ToString() };
    }

    private static char? CombineKana(char character, char mark, char fullWidth) => (character, mark) switch
    {
        ('ｳ', 'ﾞ') => 'ヴ',
        (>= 'ｶ' and <= 'ﾄ' or >= 'ﾊ' and <= 'ﾎ', 'ﾞ') => (char)(fullWidth + 1),
        (>= 'ﾊ' and <= 'ﾎ', 'ﾟ') => (char)(fullWidth + 2),
        _ => null
    };
}

internal sealed record ImeDictionary(DictionaryId Id, string Name, IReadOnlyList<DictionaryWord> Words, string Identity = "")
{
    public int ExcludedEntryCount { get; init; }
}
internal sealed record WordChange(DictionaryWord? Before, DictionaryWord? After);
internal sealed record PartOfSpeech(uint Code, string Name);
internal sealed record DictionaryLink(DictionaryId Google, DictionaryId Microsoft);
internal sealed record LinkPreview(int ToGoogle, int ToMicrosoft, int Skipped);
internal sealed record LocalWordConflict(string Id, DictionaryLink Link, WordPair Original,
    DictionaryWord? Google, DictionaryWord? Microsoft);
internal sealed record UnassignedLocalWord(string Id, DictionaryId Microsoft, DictionaryWord Word,
    IReadOnlyList<DictionaryId> GoogleDestinations);
internal sealed record LocalDestination(DictionaryId Microsoft, DictionaryId Google);
internal sealed record LocalEditHint(DictionaryId Id, string Identity, DictionaryWord Original, DictionaryWord After);
internal sealed record LocalDecisionGuard(DictionaryId Id, string Identity, string Fingerprint);
internal sealed record DictionarySyncProgress(string Status, DateTimeOffset? CheckedAt, int Pending = 0,
    int Conflicts = 0, int Routing = 0, string? Channel = null);

internal sealed record LocalDictionaryState(IReadOnlyList<ImeDictionary> Dictionaries,
    IReadOnlyList<DictionaryLink> Links, IReadOnlyList<string> Messages)
{
    public IReadOnlyList<ImeDictionary> AvailableLocalPeers(ImeKind peerIme)
    {
        var linked = Links.Select(link => peerIme == ImeKind.Google ? link.Google : link.Microsoft).ToHashSet();
        return Dictionaries.Where(item => item.Id.Ime == peerIme && item.ExcludedEntryCount == 0 && !linked.Contains(item.Id))
            .OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
    }

    public IReadOnlyDictionary<DictionaryId, DictionarySyncProgress> LocalProgress { get; init; } =
        new Dictionary<DictionaryId, DictionarySyncProgress>();
    public IReadOnlyDictionary<DictionaryId, DictionarySyncProgress> CloudProgress { get; init; } =
        new Dictionary<DictionaryId, DictionarySyncProgress>();
    public IReadOnlyList<LocalWordConflict> LocalConflicts { get; init; } = [];
    public IReadOnlyList<UnassignedLocalWord> UnassignedWords { get; init; } = [];
    public IReadOnlyList<LocalDestination> DefaultGoogleDestinations { get; init; } = [];
    public IReadOnlySet<DictionaryId> LocalSharedDictionaries { get; init; } = new HashSet<DictionaryId>();
    public IReadOnlySet<DictionaryId> CloudSharedDictionaries { get; init; } = new HashSet<DictionaryId>();
}

internal interface IDictionaryProvider
{
    ImeKind Kind { get; }
    IReadOnlyList<ImeDictionary> Read();
    IReadOnlyList<PartOfSpeech> GetPartsOfSpeech();
    void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null);
}

internal sealed record DictionaryReadFailure(DictionaryId Id, string Name, string Reason, int? ErrorCode = null);
internal sealed record DictionaryReadSnapshot(IReadOnlyList<ImeDictionary> Dictionaries,
    IReadOnlyList<DictionaryReadFailure> Failures);

internal interface IDictionarySnapshotProvider : IDictionaryProvider
{
    DictionaryReadSnapshot ReadSnapshot();
}

internal interface IDictionaryLifecycleProvider
{
    void EnsureDictionary(DictionaryId id, string name);
    void DeleteDictionary(DictionaryId id);
}

internal interface IDictionaryProjectionProvider
{
    bool SynchronizeDictionaryProjection(IReadOnlyList<LinkState> links, IReadOnlyList<ImeDictionary> dictionaries,
        IReadOnlyList<PreservedCandidate> preserved);
}

internal sealed record WordKey(string Reading, string Surface, uint PartOfSpeech, string Variant)
{
    public static WordKey Of(DictionaryWord word) => new(word.Reading, word.Surface, word.PartOfSpeech, word.Variant);
}

internal sealed record WordPair(DictionaryWord Google, DictionaryWord Microsoft);
internal sealed record LinkState(DictionaryLink Link, string GoogleIdentity, string MicrosoftIdentity,
    IReadOnlyList<WordPair> Pairs, IReadOnlyList<WordKey> HeldGoogle, IReadOnlyList<WordKey> HeldMicrosoft);
internal sealed record RetainedWord(DictionaryLink PreviousLink, string MicrosoftIdentity, WordKey Key);
internal sealed record PreservedCandidate(string Identity, DictionaryWord Word);
internal sealed record DictionaryUpdate(DictionaryId Id, string Identity, IReadOnlyList<WordChange> Changes);
internal sealed record PendingSync(IReadOnlyList<DictionaryUpdate> Updates, IReadOnlyList<LinkState> NextLinks,
    IReadOnlyList<RetainedWord> NextRetained)
{
    public bool ReplanOnRetry { get; init; }
    public IReadOnlyList<LocalDecisionGuard> DecisionGuards { get; init; } = [];
}
internal sealed record DictionaryDeleteTarget(DictionaryId Id, string Name, int WordCount)
{
    public int PendingChangeCount { get; init; }
    public string PendingDescription => PendingChangeCount == 0 ? "" : $"、未確認の変更{PendingChangeCount:N0}件を退避";
    public string Fingerprint { get; init; } = "";
}

internal sealed record ManagedDictionary(DictionaryId Id, Guid Group, string Name);
internal sealed record NewPeerSyncIntent(DictionaryId Source, DictionaryId? Previous, bool IncludeExisting,
    string DictionaryFingerprint, string LinkFingerprint, LinkPreview Preview);

internal sealed record DictionaryLifecycleOperation(bool Delete, ManagedDictionary First, ManagedDictionary? Other)
{
    public Guid? BackupOperationId { get; init; }
    public bool RemoveStandalone { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("StandaloneDeleteTarget")]
    public DictionaryDeleteTarget? SingleDeleteTarget { get; init; }
    public NewPeerSyncIntent? NewPeerSync { get; init; }
    public bool CopyMicrosoft { get; init; }
    public DictionaryId? ExistingGoogle { get; init; }
    public bool IncludeExisting { get; init; }
    public bool ImportIntoExisting { get; init; }
    public string? ExpectedIdentity { get; init; }
    public IReadOnlyList<DictionaryWord> ImportedWords { get; init; } = [];
}
internal sealed record SyncProfile(IReadOnlyList<LinkState> Links, IReadOnlyList<RetainedWord> Retained, PendingSync? Pending)
{
    public IReadOnlyList<ManagedDictionary> ManagedDictionaries { get; init; } = [];
    public DictionaryLifecycleOperation? DictionaryOperation { get; init; }
    public IReadOnlyList<LocalDestination> DefaultGoogleDestinations { get; init; } = [];
    public IReadOnlyList<LocalEditHint> EditHints { get; init; } = [];
    public IReadOnlyList<PreservedCandidate> PreservedCandidates { get; init; } = [];
    public static SyncProfile Empty { get; } = new([], [], null);
}
