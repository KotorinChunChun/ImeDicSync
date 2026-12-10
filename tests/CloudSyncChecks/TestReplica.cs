namespace ImeSync;

internal sealed class TestReplica : IDisposable
{
    public TestReplica(string directory, ImeKind primary, Func<CloudConnection, string?, ICloudStore>? openStore = null)
    {
        var microsoft = new TestDictionary(ImeKind.Microsoft);
        var google = new TestDictionary(ImeKind.Google);
        Primary = primary == ImeKind.Microsoft ? microsoft : google;
        Secondary = primary == ImeKind.Microsoft ? google : microsoft;
        var credentials = new Dictionary<string, string>();
        // Keep encryption keys in memory so the checks never touch Windows Credential Manager.
        var sync = new CloudSyncService(directory, openStore ?? Transport.Create, credentials.GetValueOrDefault,
            (id, token) => credentials[id] = token,
            readCipherKey: id => CipherKeys.GetValueOrDefault(id), writeCipherKey: (id, key) => CipherKeys[id] = key);
        Service = new LocalDictionaryService(directory, microsoft, google, () => false, () => { }, cloudSync: sync);
    }

    public LocalDictionaryService Service { get; }
    public TestDictionary Primary { get; }
    public TestDictionary Secondary { get; }
    public TestTransport Transport { get; } = new();
    public Dictionary<string, byte[]> CipherKeys { get; } = new();

    public Task<LocalDictionaryState> Sync() => Service.SyncAsync();
    public Task Add(TestDictionary dictionary, DictionaryWord word) => Edit(dictionary, null, word);
    public Task Remove(TestDictionary dictionary, DictionaryWord word) => Edit(dictionary, word, null);
    public void Dispose() => Service.Dispose();

    public async Task Edit(TestDictionary dictionary, DictionaryWord? before, DictionaryWord? after)
    {
        var expected = before is null ? null : dictionary.Native(before);
        var value = after is null ? null : dictionary.Native(after);
        var result = await Service.EditAsync(dictionary.Id, new WordChange(expected, value), dictionary.Identity);
        var words = result.Dictionaries.Single(item => item.Id == dictionary.Id).Words;
        if (expected is not null && expected != value && words.Contains(expected) ||
            value is not null && !words.Contains(value))
        {
            throw new InvalidOperationException("端末内の編集を辞書に反映できませんでした。");
        }
    }

    public async Task<bool> Contains(TestDictionary dictionary, DictionaryWord word, bool exact = true)
    {
        var actual = (await Service.RefreshAsync()).Dictionaries.Single(item => item.Id == dictionary.Id).Words;
        var expected = dictionary.Native(word);
        return exact ? actual.Contains(expected) : actual.Any(item => WordKey.Of(item) == WordKey.Of(expected));
    }

    internal sealed class TestDictionary(ImeKind kind) : IDictionaryProvider
    {
        private IReadOnlyList<DictionaryWord> words = [];
        public DictionaryId Id { get; } = new(kind, "test");
        public string Identity { get; } = Guid.NewGuid().ToString("N");
        public ImeKind Kind { get; } = kind;
        public DictionaryWord? HiddenFromRead { get; set; }

        public IReadOnlyList<ImeDictionary> Read() => HiddenFromRead is { } hidden
            ? [new(Id, "合成辞書", words.Where(word => word != hidden).ToArray(), Identity) { ExcludedEntryCount = 1 }]
            : [new(Id, "合成辞書", words, Identity)];
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [new(NativePart, "名詞")];

        public DictionaryWord Native(DictionaryWord word) => word with { PartOfSpeech = NativePart };

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            if (id != Id || expectedIdentity != Identity)
            {
                throw new InvalidOperationException("別の辞書への書き込みを拒否しました。");
            }
            var next = words.ToList();
            foreach (var change in changes)
            {
                var before = change.Before;
                var after = change.After;
                var existing = before is null ? null : ValueFor(next, before);
                var target = after is null ? null : ValueFor(next, after);
                if (after is null && existing is null ||
                    after is not null && target == after && (existing is null || existing == after))
                {
                    continue;
                }
                bool sameKey = before is not null && after is not null && WordKey.Of(before) == WordKey.Of(after);
                if (before != existing || target is not null && !sameKey || after is not null && after.PartOfSpeech != NativePart)
                {
                    throw new InvalidOperationException("単語の変更前の内容または品詞が一致しません。");
                }
                if (existing is not null)
                {
                    next.Remove(existing);
                }
                if (after is not null)
                {
                    next.Add(after);
                }
            }
            words = next;
        }

        private uint NativePart => Kind == ImeKind.Microsoft ? 100u : 1u;
        private static DictionaryWord? ValueFor(List<DictionaryWord> words, DictionaryWord reference) =>
            words.SingleOrDefault(word => WordKey.Of(word) == WordKey.Of(reference));
    }

    internal sealed class TestTransport
    {
        public bool Offline { get; set; }
        public bool LoseResponse { get; set; }
        public Action? BeforePull { get; set; }
        public List<Guid> PushAttempts { get; } = [];

        public ICloudStore Create(CloudConnection connection, string? token) =>
            new FaultInjection(this, CloudStoreFactory.Create(connection, token));

        private sealed class FaultInjection(TestTransport owner, ICloudStore inner) : ICloudStore, ICloudMetadataStore, ICloudFormatStore
        {
            private ICloudFormatStore Formatted => (ICloudFormatStore)inner;

            public CloudPayloadCodec Codec { get => Formatted.Codec; set => Formatted.Codec = value; }

            public Task<byte[]?> ReadFormatAsync(CancellationToken ct) =>
                owner.Offline ? Task.FromException<byte[]?>(new HttpRequestException("オフラインの試験")) : Formatted.ReadFormatAsync(ct);

            public Task WriteFormatAsync(byte[] bytes, byte[]? expected, CancellationToken ct) =>
                owner.Offline ? Task.FromException(new HttpRequestException("オフラインの試験"))
                : Formatted.WriteFormatAsync(bytes, expected, ct);

            public Task<bool> HasDataAsync(string layout, CancellationToken ct) => Formatted.HasDataAsync(layout, ct);

            public Task CheckAsync(CancellationToken ct) => inner.CheckAsync(ct);

            public Task<IReadOnlyDictionary<string, byte[]>> ReadMetadataAsync(string family, CancellationToken ct) =>
                owner.Offline ? Task.FromException<IReadOnlyDictionary<string, byte[]>>(new HttpRequestException("オフラインの試験"))
                : ((ICloudMetadataStore)inner).ReadMetadataAsync(family, ct);

            public Task WriteMetadataAsync(string family, string key, byte[] bytes, CancellationToken ct) =>
                owner.Offline ? Task.FromException(new HttpRequestException("オフラインの試験"))
                : ((ICloudMetadataStore)inner).WriteMetadataAsync(family, key, bytes, ct);

            public Task<IReadOnlyList<CloudBatch>> PullAsync(string channel, IReadOnlySet<Guid> known, CancellationToken ct)
            {
                owner.BeforePull?.Invoke();
                return owner.Offline
                    ? Task.FromException<IReadOnlyList<CloudBatch>>(new HttpRequestException("オフラインの試験"))
                    : inner.PullAsync(channel, known, ct);
            }

            public async Task PushAsync(string channel, CloudBatch batch, CancellationToken ct)
            {
                if (owner.Offline)
                {
                    throw new HttpRequestException("オフラインの試験");
                }
                owner.PushAttempts.Add(batch.Id);
                await inner.PushAsync(channel, batch, ct).ConfigureAwait(false);
                if (owner.LoseResponse)
                {
                    owner.LoseResponse = false;
                    throw new HttpRequestException("送信成功後の応答消失の試験");
                }
            }
        }
    }
}
