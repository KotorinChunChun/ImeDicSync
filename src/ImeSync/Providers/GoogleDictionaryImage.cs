using System.Globalization;

namespace ImeSync;

internal sealed class GoogleDictionaryImage
{
    private const int MaxDictionaries = 100;
    private readonly List<GoogleProtoField> storage;
    private readonly Dictionary<ulong, DictionaryContent> dictionaries = new();

    internal int ExcludedEntryCount { get; }
    internal GoogleDictionaryFormatIssue? FirstExcludedEntry { get; }

    internal GoogleDictionaryImage(byte[] bytes)
    {
        storage = GoogleProtoField.Parse(bytes);
        GoogleProtoField.Single(storage, 1, 0);
        int dictionaryIndex = 0;
        for (int i = 0; i < storage.Count; i++)
        {
            var field = storage[i];
            if (field.Number != 2) continue;
            if (field.Wire != 2)
                throw default(GoogleDictionaryFormatLocation).Corrupt("unexpected-wire-type", field.Offset, field.Number, field.Wire);
            var location = new GoogleDictionaryFormatLocation(field.PayloadOffset, dictionaryIndex++);
            var dictionary = new DictionaryContent(i, field.Payload, location);
            if (!dictionaries.TryAdd(dictionary.Id, dictionary))
                throw location.Corrupt("duplicate-dictionary-id", 0, 1, 0);
            ExcludedEntryCount += dictionary.ExcludedEntryCount;
            FirstExcludedEntry ??= dictionary.FirstExcludedEntry;
        }
    }

    internal IReadOnlyList<ImeDictionary> Snapshot() =>
        dictionaries.Values.Select(dictionary => new ImeDictionary(
            new(ImeKind.Google, dictionary.Id.ToString(CultureInfo.InvariantCulture)),
            dictionary.Name, dictionary.Words.Values.ToArray(), dictionary.Id.ToString(CultureInfo.InvariantCulture))
            { ExcludedEntryCount = dictionary.ExcludedEntryCount }).ToArray();

    internal byte[]? Apply(ulong id, IReadOnlyList<WordChange> changes)
    {
        if (!dictionaries.TryGetValue(id, out var dictionary))
            throw new InvalidOperationException("指定されたGoogle辞書が見つかりません。辞書一覧を更新してください。");
        dictionary.RequireWritable();
        if (!dictionary.Update(changes)) return null;
        storage[dictionary.StorageIndex] = GoogleProtoField.Bytes(2, GoogleProtoField.Encode(dictionary.Fields));
        return GoogleProtoField.Encode(storage);
    }

    internal byte[]? EnsureDictionary(ulong id, string name)
    {
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(['\0', '\t', '\r', '\n']) >= 0 ||
            GoogleProtoField.Utf8.GetByteCount(name) > 300)
        {
            throw new ArgumentException("Google辞書名は改行やタブを含まない300 UTF-8バイト以内の名前を指定してください。", nameof(name));
        }
        if (dictionaries.Values.Any(dictionary => dictionary.Id != id && dictionary.Name == name))
        {
            throw new InvalidOperationException("同じ名前のGoogle辞書が別のIDで存在します。");
        }
        if (dictionaries.TryGetValue(id, out var existing))
        {
            if (existing.Name != name)
            {
                throw new InvalidOperationException("指定されたIDのGoogle辞書に別の名前が付いています。");
            }
            return null;
        }
        if (dictionaries.Count >= MaxDictionaries)
        {
            throw new InvalidOperationException("Google辞書の件数が100件に達しています。");
        }

        var payload = GoogleProtoField.Encode([GoogleProtoField.UInt(1, id), GoogleProtoField.Text(3, name)]);
        dictionaries.Add(id, new DictionaryContent(storage.Count, payload));
        storage.Add(GoogleProtoField.Bytes(2, payload));
        return GoogleProtoField.Encode(storage);
    }

    internal byte[]? DeleteDictionary(ulong id)
    {
        if (!dictionaries.TryGetValue(id, out var dictionary)) return null;
        dictionary.RequireWritable();
        dictionaries.Remove(id);
        storage[dictionary.StorageIndex] = default;
        return GoogleProtoField.Encode(storage);
    }

    private sealed class DictionaryContent
    {
        internal readonly int StorageIndex;
        internal readonly ulong Id;
        internal readonly string Name;
        internal readonly List<GoogleProtoField> Fields;
        internal readonly Dictionary<int, DictionaryWord> Words = new();
        internal readonly int ExcludedEntryCount;
        internal readonly GoogleDictionaryFormatIssue? FirstExcludedEntry;

        internal DictionaryContent(int storageIndex, ReadOnlyMemory<byte> bytes,
            GoogleDictionaryFormatLocation location = default)
        {
            StorageIndex = storageIndex;
            Fields = GoogleProtoField.Parse(bytes, location);
            var idField = GoogleProtoField.Single(Fields, 1, 0, location);
            Id = idField?.Integer ?? 0;
            Name = GoogleProtoField.ReadText(Fields, 3, location);
            if (Id == 0) throw location.Corrupt("missing-or-zero-dictionary-id", idField?.Offset ?? 0, 1, 0);
            if (Name.Length == 0) throw location.Corrupt("empty-dictionary-name", 0, 3, 2);
            int entryIndex = 0;
            for (int i = 0; i < Fields.Count; i++)
            {
                var field = Fields[i];
                if (field.Number != 4) continue;
                if (field.Wire != 2)
                    throw location.Corrupt("unexpected-wire-type", field.Offset, field.Number, field.Wire);
                var entry = new GoogleDictionaryFormatLocation(location.MessageOffset + field.PayloadOffset,
                    location.DictionaryIndex, entryIndex++);
                var parts = GoogleProtoField.Parse(field.Payload, entry);
                var posField = GoogleProtoField.Single(parts, 5, 0, entry);
                ulong pos = posField?.Integer ?? 1;
                if (pos > uint.MaxValue) throw entry.Corrupt("position-out-of-range", posField!.Value.Offset, 5, 0);
                var word = new DictionaryWord(GoogleProtoField.ReadText(parts, 1, entry), GoogleProtoField.ReadText(parts, 2, entry),
                    (uint)pos, GoogleProtoField.ReadText(parts, 4, entry), GoogleProtoField.ReadText(parts, 12, entry));
                if (word.Reading.Length == 0 || word.Surface.Length == 0)
                {
                    // The native tool saves exactly this blank noun row when creating an empty dictionary.
                    if (word.Reading.Length == 0 && word.Surface.Length == 0 && word.Comment.Length == 0 &&
                        pos == 1 && parts.Count == 4 && parts.All(item => item.Number is 1 or 2 or 4 or 5))
                    {
                        continue;
                    }
                    ExcludedEntryCount++;
                    FirstExcludedEntry ??= word.Reading.Length == 0
                        ? entry.Describe("empty-reading", 0, 1, 2)
                        : entry.Describe("empty-surface", 0, 2, 2);
                    // Keep Fields[i] intact. Only this entry's dictionary view omits the word.
                    continue;
                }
                Words.Add(i, word);
            }
        }

        internal void RequireWritable()
        {
            if (ExcludedEntryCount > 0)
                throw new InvalidOperationException("読み取れない登録語があるため、このGoogle辞書は変更・削除できません。");
        }

        internal bool Update(IReadOnlyList<WordChange> changes)
        {
            var index = Words.GroupBy(pair => WordKey.Of(pair.Value)).ToDictionary(
                group => group.Key, group => group.Select(pair => pair.Key).ToList());
            bool changed = false;
            foreach (var change in changes)
            {
                var before = change.Before;
                var after = change.After;
                if (before is null && after is null) throw new ArgumentException("変更する単語がありません。");
                if (after is not null) Validate(after, before);
                var oldMatches = before is null ? null : index.GetValueOrDefault(WordKey.Of(before));
                var newMatches = after is null ? null : index.GetValueOrDefault(WordKey.Of(after));
                int oldSlot = Exact(oldMatches, before);
                int newSlot = Exact(newMatches, after);
                if (oldSlot < 0)
                {
                    if (newSlot >= 0 && (oldMatches?.Count is null or 0 || oldMatches == newMatches)) continue;
                    if (oldMatches?.Count > 0) throw Conflict();
                    if (after is null) continue;
                    if (before is not null || newMatches?.Count > 0) throw Conflict();
                }
                else if (newSlot == oldSlot) continue;
                else if (newMatches?.Any(slot => slot != oldSlot) == true) throw Conflict();

                if (oldSlot >= 0)
                {
                    oldMatches!.Remove(oldSlot);
                    Words.Remove(oldSlot);
                }
                if (after is null)
                {
                    Fields[oldSlot] = default;
                }
                else
                {
                    var encoded = EncodeWord(oldSlot >= 0 ? Fields[oldSlot].Payload : default, before, after);
                    int slot = oldSlot >= 0 ? oldSlot : Fields.Count;
                    if (oldSlot >= 0) Fields[oldSlot] = encoded;
                    else Fields.Add(encoded);
                    Words.Add(slot, after);
                    var key = WordKey.Of(after);
                    if (!index.TryGetValue(key, out var matches)) index.Add(key, matches = new());
                    matches.Add(slot);
                }
                changed = true;
            }
            if (Words.Count > 1_000_000)
                throw new InvalidOperationException("Google辞書の登録件数の上限を超えています。");
            return changed;
        }

        private int Exact(List<int>? candidates, DictionaryWord? expected)
        {
            int match = -1;
            if (candidates is null) return match;
            foreach (int slot in candidates)
            {
                if (Words[slot] != expected) continue;
                if (match >= 0) throw Conflict();
                match = slot;
            }
            return match;
        }

        private static InvalidOperationException Conflict() =>
            new("Google辞書の対象語が変更されているか、同じ語が複数あります。辞書一覧を更新してください。");

        private static void Validate(DictionaryWord word, DictionaryWord? previous)
        {
            if (word.Reading.Length == 0 || word.Surface.Length == 0)
                throw new ArgumentException("よみと単語を入力してください。");
            if (word.PartOfSpeech >= GoogleDictionaryProvider.Positions.Count && word.PartOfSpeech != previous?.PartOfSpeech)
                throw new ArgumentException("Google辞書の品詞を選んでください。");
            foreach (string field in new[] { word.Reading, word.Surface, word.Comment, word.Variant })
            {
                if (field.IndexOfAny(['\0', '\t', '\r', '\n']) >= 0 || GoogleProtoField.Utf8.GetByteCount(field) > 300)
                    throw new ArgumentException("Google辞書の各項目はUTF-8で300バイト以内とし、改行・タブを含めないでください。");
            }
        }

        private static GoogleProtoField EncodeWord(ReadOnlyMemory<byte> original, DictionaryWord? before, DictionaryWord after)
        {
            var fields = GoogleProtoField.Parse(original);
            void Replace(GoogleProtoField field)
            {
                int index = fields.FindIndex(item => item.Number == field.Number);
                if (index >= 0) fields[index] = field;
                else fields.Add(field);
            }
            if (before?.Reading != after.Reading) Replace(GoogleProtoField.Text(1, after.Reading));
            if (before?.Surface != after.Surface) Replace(GoogleProtoField.Text(2, after.Surface));
            if (before?.PartOfSpeech != after.PartOfSpeech) Replace(GoogleProtoField.UInt(5, after.PartOfSpeech));
            if ((before?.Comment ?? "") != after.Comment) Replace(GoogleProtoField.Text(4, after.Comment));
            if ((before?.Variant ?? "") != after.Variant) Replace(GoogleProtoField.Text(12, after.Variant));
            return GoogleProtoField.Bytes(4, GoogleProtoField.Encode(fields));
        }
    }
}
