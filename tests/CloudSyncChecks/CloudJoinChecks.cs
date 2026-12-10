namespace ImeSync;

internal static class CloudJoinChecks
{
    public static async Task RunAsync(DirectoryInfo root)
    {
        var location = root.CreateSubdirectory("destination").FullName;
        var remoteGoogle = new JoinDictionaryProvider(ImeKind.Google);
        var remoteMicrosoft = new JoinDictionaryProvider(ImeKind.Microsoft);
        var localGoogle = new JoinDictionaryProvider(ImeKind.Google);
        var localMicrosoft = new JoinDictionaryProvider(ImeKind.Microsoft);
        using var remote = Open("source", remoteMicrosoft, remoteGoogle);
        using var local = Open("target", localMicrosoft, localGoogle);

        var fromRemote = Word("こうもく", "共有試験項目");
        var fromLocal = Word("はっしん", "初回送信語");
        var matching = Word("いっち", "既存一致語");
        var remoteChoice = Word("かさなり", "同一キー") with { Comment = "同期先" };
        var localChoice = remoteChoice with { Comment = "手元" };
        var deleted = Word("さくじょ", "過去の共有語");
        var untouched = Word("たいしょうがい", "対象外試験語");
        remoteGoogle.SetPrimary(fromRemote, matching, remoteChoice, deleted);
        localGoogle.SetPrimary(fromLocal, matching, localChoice, deleted);
        localMicrosoft.SetPrimary(untouched);

        await remote.SaveCloudConnectionAsync(CloudBackend.OneDrive, location, "", null);
        await local.SaveCloudConnectionAsync(CloudBackend.OneDrive, location, "", null);
        await remote.SetCloudBindingAsync(remoteGoogle.Primary.Id, "同期辞書", includeExisting: true);
        await remote.SetCloudBindingAsync(remoteMicrosoft.Primary.Id, "空の同期辞書", includeExisting: true);
        await remote.SyncAsync();
        remoteGoogle.SetPrimary(fromRemote, matching, remoteChoice);
        await remote.SyncAsync();

        var choices = await local.GetCloudJoinChoicesAsync();
        Require(choices.Channels is [{ JoinedHere: false }, { JoinedHere: false }] &&
            choices.Channels.Any(channel => channel.Name == "空の同期辞書"), "空の同期辞書を含めて一覧表示");
        var request = new CloudJoinRequest("同期辞書", ImeKind.Google, localGoogle.Primary.Id, null, IncludeExisting: true);
        var preview = await local.PreviewCloudJoinAsync(request);
        Require(preview is { Send: 1, Receive: 1, AlreadyShared: 1, RetainedLocally: 2 },
            "既存辞書で送信・受信・一致・保持を別々に計数");

        localGoogle.SetPrimary(fromLocal with { Comment = "確認後の変更" }, matching, localChoice, deleted);
        await Reject(async () => await local.JoinCloudDictionaryAsync(request, preview.Fingerprint), "確認後に変わった手元の辞書を拒否");
        localGoogle.SetPrimary(fromLocal, matching, localChoice, deleted);
        var joined = await local.JoinCloudDictionaryAsync(request, preview.Fingerprint);
        Require(joined is { Sent: 1, Received: 1, Pending: false } &&
            localGoogle.Primary.Words.ToHashSet().SetEquals([fromRemote, fromLocal, matching, localChoice, deleted]),
            "既存辞書に受信語だけを追加し、同一キーの異なる内容と過去の削除語を保持");
        await remote.SyncAsync();
        Require(remoteGoogle.Primary.Words.ToHashSet().SetEquals([fromRemote, fromLocal, matching, remoteChoice]),
            "手元の新規語だけが送られ、削除済み語は復活しない");
        await Reject(async () => await local.PreviewCloudJoinAsync(request with { Channel = "空の同期辞書" }),
            "既存の同期設定を上書きしない");

        var create = new CloudJoinRequest("空の同期辞書", ImeKind.Microsoft, null, "受信専用試験", IncludeExisting: false);
        var empty = await local.PreviewCloudJoinAsync(create);
        Require(empty is { Send: 0, Receive: 0 }, "空の同期辞書で初回件数は0件");
        remoteMicrosoft.SetPrimary(fromRemote);
        await remote.SyncAsync();
        await Reject(async () => await local.JoinCloudDictionaryAsync(create, empty.Fingerprint), "確認後に変わった同期先を拒否");
        Require(localMicrosoft.Read().Count == 1, "新規辞書は確認が一致するまで作成されない");
        var receive = await local.PreviewCloudJoinAsync(create);
        Require(receive is { Send: 0, Receive: 1 }, "新規辞書で初回受信をプレビュー");
        var created = await local.JoinCloudDictionaryAsync(create, receive.Fingerprint);
        Require(created is { Sent: 0, Received: 1, Pending: false } &&
            localMicrosoft.Read().Single(item => item.Id == created.Dictionary) is { Name: "受信専用試験" } received &&
            received.Words.SequenceEqual([fromRemote with { PartOfSpeech = 100 }]) &&
            localMicrosoft.Primary.Words.SequenceEqual([untouched with { PartOfSpeech = 100 }]),
            "新規辞書だけに受信語を追加し、選択外の既存辞書を保持");
        var participating = await local.GetCloudJoinChoicesAsync();
        Require(participating.Channels.Count == 2 && participating.Channels.All(channel => channel.JoinedHere),
            "参加状態を一覧に表示");
        Console.WriteLine("合格　同期辞書参加の2方式、初回件数、確認後の変更の拒否、既存語と対象外辞書の保持");

        LocalDictionaryService Open(string name, JoinDictionaryProvider microsoft, JoinDictionaryProvider google) =>
            new(root.CreateSubdirectory(name).FullName, microsoft, google, () => false, () => { });
    }

    private static DictionaryWord Word(string reading, string surface) => new(reading, surface, 1);

    private static async Task Reject(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException($"同期辞書への参加　{message}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"同期辞書への参加　{message}");
        }
    }

    private sealed class JoinDictionaryProvider : IDictionaryProvider, IDictionaryLifecycleProvider
    {
        private readonly Dictionary<DictionaryId, ImeDictionary> dictionaries = [];
        private readonly DictionaryId primaryId;
        public ImeKind Kind { get; }
        public ImeDictionary Primary => dictionaries[primaryId];

        public JoinDictionaryProvider(ImeKind kind)
        {
            Kind = kind;
            primaryId = new DictionaryId(kind, "fixture");
            EnsureDictionary(primaryId, "既存辞書");
        }

        public void SetPrimary(params DictionaryWord[] words) =>
            dictionaries[primaryId] = Primary with { Words = words.Select(word => word with { PartOfSpeech = NativePart }).ToArray() };

        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Values.ToArray();
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [new(NativePart, "名詞")];

        public void EnsureDictionary(DictionaryId id, string name) => dictionaries.TryAdd(id, new ImeDictionary(id, name, [], id.Value));

        public void DeleteDictionary(DictionaryId id) => throw new InvalidOperationException("辞書の削除は試験対象外です。");

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            var dictionary = dictionaries[id];
            Require(dictionary.Identity == expectedIdentity, "辞書の同一性を検証して書き込む");
            var words = dictionary.Words.ToList();
            foreach (var change in changes)
            {
                if (change.Before is { } before)
                {
                    Require(words.Remove(before), "変更前の語がない");
                }
                if (change.After is { } after)
                {
                    Require(after.PartOfSpeech == NativePart && !words.Any(word => WordKey.Of(word) == WordKey.Of(after)),
                        "異なる語を上書きしない");
                    words.Add(after);
                }
            }
            dictionaries[id] = dictionary with { Words = words.ToArray() };
        }

        private uint NativePart => Kind == ImeKind.Microsoft ? 100u : 1u;
    }
}
