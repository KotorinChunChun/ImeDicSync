using System.Globalization;
using System.Text;

namespace ImeSync;

internal static class CloudReplica
{
    public static IReadOnlyDictionary<Guid, IReadOnlyList<CloudOperation>> Heads(CloudLane lane) =>
        CloudMerge.Heads(lane.Inbox.Concat(lane.Outbox).SelectMany(batch => batch.Operations));

    public static CloudLane Observe(CloudLane lane, ImeDictionary dictionary, Action<WordChange>? recordChange = null)
    {
        var actual = Index(dictionary);
        var seen = lane.Seen.ToDictionary(item => item.WordId);
        var used = new HashSet<WordKey>(lane.Held);
        var edits = lane.Edits.ToList();
        var operations = new List<CloudOperation>();

        foreach (var item in lane.Seen.Where(item => item.Native is not null))
        {
            var before = item.Native!;
            var key = WordKey.Of(before);
            var intent = edits.SingleOrDefault(edit => edit.Before == before);
            var sourceKey = intent is null ? key : WordKey.Of(intent.After);
            if (intent is not null)
            {
                var intended = Find(actual, sourceKey);
                if (intended != intent.After || (sourceKey != key && actual.ContainsKey(key)))
                {
                    sourceKey = key;
                }
                else
                {
                    edits.Remove(intent);
                }
            }
            used.Add(sourceKey);
            if (actual.TryGetValue(sourceKey, out var variants) && variants.Length != 1)
            {
                continue;
            }
            var after = Find(actual, sourceKey);
            if (after != before)
            {
                if (after is not null && sourceKey != key && lane.Seen.Any(other => other.WordId != item.WordId &&
                    other.Native is not null && WordKey.Of(other.Native) == sourceKey))
                {
                    continue;
                }
                Record(item.WordId, item.Parents, before, after);
            }
        }

        foreach (var (key, options) in actual)
        {
            if (options.Length != 1 || used.Contains(key))
            {
                continue;
            }
            var word = options[0];
            Guid wordId = CloudMerge.InitialWordId(ToCloud(word, dictionary.Id.Ime));
            var prior = seen.GetValueOrDefault(wordId);
            if (prior?.Native is not null)
            {
                wordId = Guid.NewGuid();
                prior = null;
            }
            Record(wordId, prior?.Parents ?? [], prior?.Native, word);
        }

        var current = lane with
        {
            Seen = seen.Values.ToArray(),
            Held = lane.Held.Where(actual.ContainsKey).ToArray(),
            Edits = edits.Where(intent => actual.ContainsKey(WordKey.Of(intent.Before))).ToArray()
        };
        return Append(current, operations);

        void Record(Guid wordId, Guid[] parents, DictionaryWord? before, DictionaryWord? after)
        {
            var operationId = Guid.NewGuid();
            operations.Add(new CloudOperation(operationId, wordId, parents, after is null ? null : ToCloud(after, dictionary.Id.Ime)));
            seen[wordId] = new CloudSeen(wordId, after, [operationId]);
            recordChange?.Invoke(new(before, after));
        }
    }

    public static CloudLane StageRemote(CloudLane lane, ImeDictionary dictionary,
        IReadOnlyDictionary<Guid, IReadOnlyList<CloudOperation>> heads, ICollection<string> messages)
    {
        var actual = Index(dictionary);
        var seen = lane.Seen.ToDictionary(item => item.WordId);
        var owners = lane.Seen.Where(item => item.Native is not null).GroupBy(item => WordKey.Of(item.Native!))
            .ToDictionary(group => group.Key, group => group.Select(item => item.WordId).ToHashSet());
        var planned = new HashSet<WordKey>();
        var updates = new List<CloudApply>();
        int unsupported = 0;
        int collisions = 0;
        foreach (var (id, versions) in heads)
        {
            var distinct = versions.Select(operation => operation.Word).Distinct().ToArray();
            if (distinct.Length != 1)
            {
                continue;
            }
            var prior = seen.GetValueOrDefault(id)?.Native;
            DictionaryWord? desired = null;
            if (distinct[0] is { } word && !TryToNative(word, dictionary.Id.Ime, out desired))
            {
                unsupported++;
                continue;
            }

            var next = new CloudSeen(id, desired, versions.Select(version => version.Id).ToArray());
            if (prior == desired)
            {
                seen[id] = next;
                continue;
            }
            if (desired is not null)
            {
                var desiredKey = WordKey.Of(desired);
                var ownKey = prior is null ? null : WordKey.Of(prior);
                bool otherOwns = owners.TryGetValue(desiredKey, out var other) && other.Any(owner => owner != id);
                bool occupied = actual.TryGetValue(desiredKey, out var list) && (list.Length != 1 ||
                    (ownKey != desiredKey && list[0] != desired));
                if (lane.Held.Contains(desiredKey) || occupied || otherOwns || !planned.Add(desiredKey))
                {
                    collisions++;
                    continue;
                }
                if (prior is null && Find(actual, desiredKey) == desired)
                {
                    seen[id] = next;
                    continue;
                }
            }
            if (prior is not null && Find(actual, WordKey.Of(prior)) != prior)
            {
                collisions++;
                continue;
            }
            updates.Add(new CloudApply(next, new WordChange(prior, desired)));
        }

        if (unsupported > 0)
        {
            messages.Add($"{lane.Binding.Name}　このIMEでは再現できない単語 {unsupported}件");
        }
        if (collisions > 0)
        {
            messages.Add($"{lane.Binding.Name}　同じ読み・表記・品詞の単語が重なり反映を保留 {collisions}件");
        }
        return lane with { Seen = seen.Values.ToArray(), Applying = updates };
    }

    public static CloudLane Append(CloudLane lane, IEnumerable<CloudOperation> operations)
    {
        var batches = operations.Chunk(100).Select(chunk => new CloudBatch(Guid.NewGuid(), chunk)).ToArray();
        return batches.Length == 0 ? lane : lane with { Outbox = [.. lane.Outbox, .. batches] };
    }

    public static CloudLane ResumeWithoutUploadingInactiveChanges(CloudLane lane, ImeDictionary dictionary)
    {
        var actual = Index(dictionary);
        var seen = lane.Seen.Select(item => item.Native is not null
            ? item with { Native = Find(actual, WordKey.Of(item.Native)) }
            : item).ToArray();
        var tracked = lane.Seen.Where(item => item.Native is not null)
            .Select(item => WordKey.Of(item.Native!)).ToHashSet();
        return lane with
        {
            Seen = seen, Held = actual.Keys.Where(key => !tracked.Contains(key)).ToArray(), Edits = [], NeedsRebase = false
        };
    }

    private static Dictionary<WordKey, DictionaryWord[]> Index(ImeDictionary dictionary) =>
        dictionary.Words.GroupBy(WordKey.Of).ToDictionary(group => group.Key, group => group.Distinct().ToArray());

    private static DictionaryWord? Find(Dictionary<WordKey, DictionaryWord[]> index, WordKey key) =>
        index.GetValueOrDefault(key) is { Length: 1 } words ? words[0] : null;

    internal static CloudWord ToCloud(DictionaryWord word, ImeKind kind)
    {
        var mapping = LocalSyncPlan.CommonParts.FirstOrDefault(pair => pair.Microsoft == word.PartOfSpeech);
        string part = kind == ImeKind.Google || mapping != default
            ? $"g:{(kind == ImeKind.Google ? word.PartOfSpeech : mapping.Google).ToString(CultureInfo.InvariantCulture)}"
            : $"m:{word.PartOfSpeech.ToString(CultureInfo.InvariantCulture)}";
        string variant = word.Variant.Length == 0 ? "" : $"{(kind == ImeKind.Google ? 'g' : 'm')}:{word.Variant}";
        return new CloudWord(word.Reading, word.Surface, part, word.Comment, variant);
    }

    internal static bool TryToNative(CloudWord word, ImeKind kind, out DictionaryWord? native)
    {
        native = null;
        if (string.IsNullOrWhiteSpace(word.Reading) || string.IsNullOrWhiteSpace(word.Surface) ||
            word.Part is not { Length: > 2 } || word.Part[1] != ':' || word.Comment is null || word.Variant is null ||
            !uint.TryParse(word.Part.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint part))
        {
            return false;
        }
        char fieldOwner = kind == ImeKind.Google ? 'g' : 'm';
        if (word.Variant.Length != 0 && !word.Variant.StartsWith($"{fieldOwner}:", StringComparison.Ordinal))
        {
            return false;
        }
        if (word.Part[0] != fieldOwner)
        {
            var mapping = LocalSyncPlan.CommonParts.FirstOrDefault(pair =>
                fieldOwner == 'm' && word.Part[0] == 'g' && pair.Google == part);
            if (mapping == default)
            {
                return false;
            }
            part = mapping.Microsoft;
        }
        var variant = word.Variant.Length == 0 ? "" : word.Variant[2..];
        var fields = new[] { word.Reading, word.Surface, word.Comment, variant };
        if (fields.Any(field => field.Any(char.IsControl)) ||
            kind == ImeKind.Microsoft && (variant.Length != 0 || word.Reading.Length > 60 ||
                word.Surface.Length > 60 || word.Comment.Length > 127) ||
            kind == ImeKind.Google && (part > 44 || fields.Any(field => Encoding.UTF8.GetByteCount(field) > 300)))
        {
            return false;
        }
        native = DictionaryWordFormat.ForWrite(kind, new DictionaryWord(word.Reading, word.Surface, part, word.Comment, variant));
        return true;
    }
}
