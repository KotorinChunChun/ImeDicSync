namespace ImeSync;

using System.Security.Cryptography;
using System.Text;

internal static class Program
{
    private static readonly DictionaryWord FromA = new("かすみ", "霞試験", 1);
    private static readonly DictionaryWord FromB = new("すぎ", "杉試験", 1);
    private static readonly DictionaryWord Concurrent = new("つき", "月試験", 1);
    private static readonly DictionaryWord EditedA = new("つきあかり", "月明かり試験", 1, "Aの編集");
    private static readonly DictionaryWord EditedB = new("つきかげ", "月影試験", 1, "Bの編集");
    private static readonly DictionaryWord Other = new("ふゆ", "冬試験", 1);
    private static readonly DictionaryWord Excluded = new("もみじ", "除外試験", 1);
    private static readonly DictionaryWord Retry = new("ゆき", "再送試験", 1);
    private static readonly DictionaryWord Drive = new("はる", "接続切替試験", 1);

    public static async Task<int> Main(string[] args)
    {
        string? repository = Environment.GetEnvironmentVariable("IMESYNC_TEST_GITHUB_REPO");
        string? branch = Environment.GetEnvironmentVariable("IMESYNC_TEST_GITHUB_BRANCH");
        string? token = Environment.GetEnvironmentVariable("IMESYNC_TEST_GITHUB_TOKEN");
        bool live = !string.IsNullOrWhiteSpace(repository);
        DirectoryInfo? temporary = null;
        int result = 0;
        try
        {
            if (args is ["--pause-only"])
            {
                temporary = Directory.CreateTempSubdirectory("imedicsync-pause-checks-");
                await CheckPause(temporary);
                return 0;
            }
            if (args.Length > 0) throw new ArgumentException("Unknown test filter.");
            if (new[] { repository, branch, token }.Any(value => !string.IsNullOrWhiteSpace(value)) &&
                new[] { repository, branch, token }.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException("GitHub実機検証にはリポジトリ、ブランチ、接続用資格情報の3項目が必要です。");
            }

            await GitHubChecks.RunAsync();
            temporary = Directory.CreateTempSubdirectory("imesync-cloud-sync-checks-");
            await CloudJoinChecks.RunAsync(temporary.CreateSubdirectory("join"));
            await WordReceiptChecks.RunAsync(temporary.CreateSubdirectory("receipts"));
            await FormatChecks.RunAsync(temporary.CreateSubdirectory("format"));
            TestGitHubAppConnection(temporary.CreateSubdirectory("app-account"));
            await CheckPause(temporary.CreateSubdirectory("pause"));
            Console.WriteLine(live ? "接続先　GitHubの試験用非公開リポジトリ" : "接続先　隔離した同期フォルダー");
            await TestAsync(temporary, live, repository, branch, token);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"失敗　{error.GetType().Name}　{Redact(error.Message, token)}");
            result = 1;
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    await DeleteTemporary(temporary);
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"試験用データの後片付けに失敗　{error.GetType().Name}　{Redact(error.Message, token)}");
                    result = 1;
                }
            }
        }
        return result;
    }

    private static async Task CheckPause(DirectoryInfo root)
    {
        var shared = root.CreateSubdirectory("data").FullName;
        using var a = new TestReplica(root.CreateSubdirectory("a").FullName, ImeKind.Google);
        using var b = new TestReplica(root.CreateSubdirectory("b").FullName, ImeKind.Microsoft);
        foreach (var pc in new[] { a, b })
        {
            await pc.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, shared, "", null);
            await pc.Service.SetCloudBindingAsync(pc.Primary.Id, "停止試験", true);
        }

        await a.Add(a.Primary, Concurrent);
        await a.Sync();
        await b.Sync();
        Require(await b.Contains(b.Primary, Concurrent), "送信対象の既存語を準備できません。");
        await a.Add(a.Primary, Other);
        var state = await a.Service.PauseCloudAsync();
        Require(state.Active is null && state.Paused is not null, "一時停止を未接続と区別");
        await a.Add(a.Primary, FromA);
        await a.Sync();
        await b.Sync();
        Require(!await b.Contains(b.Primary, FromA), "停止中に送信しない");
        var preview = await a.Service.PreviewResumeCloudAsync();
        Require(preview.CanInclude && preview.Dictionaries.Single() is { Added: 1, QueuedBeforePause: 1 } first &&
            first.Sending == new CloudDeltaCount(1, 0, 0) && first.KeptLocally == new CloudDeltaCount(0, 0, 0),
            "停止前の送信待ちと停止中の追加を区別");
        await a.Service.ResumeCloudAsync(false);
        await a.Sync();
        await b.Sync();
        Require(!await b.Contains(b.Primary, FromA) && await b.Contains(b.Primary, Other),
            "既定の再開では停止前の送信待ちだけを送信");

        await a.Service.PauseCloudAsync();
        await a.Add(a.Primary, FromB);
        preview = await a.Service.PreviewResumeCloudAsync();
        var excluded = FromA with { Comment = "PC内専用の変更" };
        await a.Edit(a.Primary, FromA, excluded);
        var tracked = Concurrent with { Comment = "送信する変更" };
        await a.Edit(a.Primary, Concurrent, tracked);
        try
        {
            await a.Service.ResumeCloudAsync(true, preview.Fingerprint);
            throw new Exception("古い再開確認を受理しました。");
        }
        catch (InvalidOperationException) { }
        preview = await a.Service.PreviewResumeCloudAsync();
        Require(preview.Dictionaries.Single() is { Changed: 2, QueuedBeforePause: 0 } mixed &&
            mixed.Sending == new CloudDeltaCount(1, 1, 0) && mixed.KeptLocally == new CloudDeltaCount(0, 1, 0),
            "送信予定の変更と送信対象外の既存語の変更を分離");
        await a.Service.ResumeCloudAsync(true, preview.Fingerprint);
        await a.Sync();
        await b.Sync();
        Require(await b.Contains(b.Primary, FromB) && !await b.Contains(b.Primary, FromA, exact: false) &&
            await b.Contains(b.Primary, tracked) && await a.Contains(a.Primary, excluded),
            "確認した変更だけを送り、対象外の既存語とその編集を手元に保持");

        await a.Service.PauseCloudAsync();
        await a.Remove(a.Primary, tracked);
        await a.Remove(a.Primary, excluded);
        preview = await a.Service.PreviewResumeCloudAsync();
        Require(preview.Dictionaries.Single() is { Removed: 2 } deleted &&
            deleted.Sending == new CloudDeltaCount(0, 0, 1) && deleted.KeptLocally == new CloudDeltaCount(0, 0, 1),
            "送信される削除と手元の辞書だけからの削除を分離");
        await a.Service.ResumeCloudAsync(true, preview.Fingerprint);
        await a.Sync();
        await b.Sync();
        Require(!await b.Contains(b.Primary, tracked, exact: false) && await b.Contains(b.Primary, FromB),
            "相手PCへ送った削除と無関係な語の保持");

        var pcId = await b.Service.GetCurrentDeviceIdAsync();
        await a.Service.SetDeviceAliasAsync(pcId, "合成試験PC");
        var word = await a.Service.GetWordSyncStatusAsync(a.Primary.Id, FromB);
        Require(word.Stages.Any(stage => stage.DeviceId == pcId && stage.DeviceAlias == "合成試験PC"), "確認済み端末にローカル表示名を付ける");
        Console.WriteLine("成功　一時停止、再開プレビューの送信予定・このPCに保持・停止前の送信待ち、古い確認の拒否、端末の表示名");
    }

    private static void TestGitHubAppConnection(DirectoryInfo directory)
    {
        var tokens = new List<string?>();
        var manualCredentials = new Dictionary<string, string>();
        int reads = 0;
        var dictionary = new TestReplica.TestDictionary(ImeKind.Google).Read().Single();
        IReadOnlyList<ImeDictionary> dictionaries = [dictionary];
        CloudSyncService Open() => new(directory.FullName, (_, token) =>
        {
            tokens.Add(token);
            return new TestReplica.TestTransport().Create(new CloudConnection("mock", CloudBackend.OneDrive, directory.FullName, ""), null);
        }, manualCredentials.GetValueOrDefault, (id, token) => manualCredentials[id] = token,
            (account, _) => Task.FromResult(account == 42 ? $"app-token-{++reads}" : throw new InvalidOperationException("認証したアカウントが一致しません。")));

        var original = Open();
        original.SaveConnection(CloudBackend.GitHub, "qa/ImeDictionary", "stable", "old-pat", dictionaries);
        original.Bind(dictionary.Id, dictionary, "辞書", false);
        string originalId = original.State(dictionaries).Active!.Id;
        original.SaveGitHubAppConnection(new GitHubRepositoryChoice("qa/ImeDictionary", "stable"), 42, dictionaries);

        var reopened = Open();
        var state = reopened.State(dictionaries);
        Require(state.Active is { Branch: "stable", GitHubAppAccountId: 42 } && state.Active.Id == originalId &&
            state.Bindings.Single().Dictionary == dictionary.Id && tokens.SequenceEqual(["old-pat", "app-token-1"]),
            "GitHub認証の切り替えで接続先や辞書の関連付けが変わりました。");
        _ = reopened.Synchronize(dictionaries, _ => dictionary, (_, _, _) => throw new InvalidOperationException(), force: true);
        Require(tokens[^1] == "app-token-2", "常駐同期がGitHub Appのトークンを取り直していません。");
        reopened.SaveConnection(CloudBackend.GitHub, "qa/ImeDictionary", "stable", null, dictionaries);
        Require(tokens[^1] == "app-token-3", "既存のGitHub App接続が認証を再利用できません。");
        reopened.SaveConnection(CloudBackend.GitHub, "qa/ImeDictionary", "stable", "new-pat", dictionaries);
        Require(reopened.State(dictionaries).Active?.GitHubAppAccountId is null && manualCredentials[originalId] == "new-pat" && reads == 3,
            "手動トークン接続に切り替えられません。");
        string settings = File.ReadAllText(Path.Combine(directory.FullName, "cloud-sync.json"));
        Require(tokens.All(token => token is not null && !settings.Contains(token, StringComparison.Ordinal)), "認証情報が設定ファイルに記録されました。");
        Confirm("GitHub App認証の再利用、既存辞書設定の保持と手動認証への切替");
    }

    private static async Task TestAsync(DirectoryInfo root, bool live, string? repository, string? branch, string? token)
    {
        string channel = $"試験-{Guid.NewGuid():N}";
        string location = live ? repository! : root.CreateSubdirectory("one-drive").FullName;
        var backend = live ? CloudBackend.GitHub : CloudBackend.OneDrive;
        using var pcA = new TestReplica(root.CreateSubdirectory("pc-a").FullName, ImeKind.Google);
        using var pcB = new TestReplica(root.CreateSubdirectory("pc-b").FullName, ImeKind.Microsoft);
        var connectionA = await pcA.Service.SaveCloudConnectionAsync(backend, location, branch ?? "", token);
        await pcB.Service.SaveCloudConnectionAsync(backend, location, branch ?? "", token);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: true);
        await pcB.Service.SetCloudBindingAsync(pcB.Primary.Id, channel, includeExisting: true);

        await pcA.Add(pcA.Primary, FromA);
        await pcB.Add(pcB.Primary, FromB);
        await pcA.Sync();
        await pcB.Sync();
        await pcA.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);
        await RequireBoth(pcA, pcB, FromB, present: true);
        Confirm("両PCで追加し、両方の辞書に反映");

        await pcA.Remove(pcA.Primary, FromB);
        await pcB.Remove(pcB.Primary, FromA);
        await pcA.Sync();
        await pcB.Sync();
        await pcA.Sync();
        await RequireBoth(pcA, pcB, FromA, present: false);
        await RequireBoth(pcA, pcB, FromB, present: false);
        Confirm("相手PCから受信した語を両PCで削除し、両方に反映");

        int sends = pcA.Transport.PushAttempts.Count;
        await pcA.Add(pcA.Secondary, Excluded);
        await pcA.Sync();
        await pcB.Sync();
        Require(pcA.Transport.PushAttempts.Count == sends, "対象外の辞書だけを編集した際に送信が発生しました。");
        Require(await pcA.Contains(pcA.Secondary, Excluded), "対象外のローカル辞書で編集できませんでした。");
        Require(!await pcB.Contains(pcB.Primary, Excluded) && !await pcB.Contains(pcB.Secondary, Excluded),
            "相手PCに対象外の単語が到達しました。");
        Confirm("同期対象外の辞書に送信も受信も発生しない");

        await pcA.Add(pcA.Primary, Concurrent);
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, Concurrent, present: true);
        await EditWhileOffline(pcA, Concurrent, EditedA);
        await EditWhileOffline(pcB, Concurrent, EditedB);
        await pcA.Sync();
        await pcB.Sync();
        await pcA.Sync();
        var conflictA = await RequireConflict(pcA, channel);
        var conflictB = await RequireConflict(pcB, channel);
        Require(conflictA.WordId == conflictB.WordId &&
            conflictA.Choices.Select(choice => choice.Word?.Surface).ToHashSet().SetEquals([EditedA.Surface, EditedB.Surface]),
            "同一語への読み・表記の同時編集が一つの競合にまとまりませんでした。");
        Require(await pcA.Contains(pcA.Primary, EditedA) && await pcB.Contains(pcB.Primary, EditedB),
            "競合の検知前に端末のどちらかが上書きされました。");
        await pcB.Add(pcB.Primary, Other);
        await pcB.Sync();
        await pcA.Sync();
        await RequireBoth(pcA, pcB, Other, present: true);
        await RequireConflict(pcA, channel);
        Confirm("読みと表記の同時編集を両案として保持し、別の単語を並行同期");

        await Resolve(pcA, conflictA, choice => choice.Word?.Surface == EditedB.Surface);
        await pcB.Sync();
        await RequireBoth(pcA, pcB, EditedB, present: true);
        await RequireBoth(pcA, pcB, EditedA, present: false);
        Require((await pcA.Service.GetCloudStateAsync()).Conflicts.Count == 0 &&
            (await pcB.Service.GetCloudStateAsync()).Conflicts.Count == 0, "解決後に競合が残っています。");
        Confirm("候補選択による解決を両PCに反映");

        var editedAgain = EditedB with { Reading = "つきのかげ", Surface = "月の影試験" };
        await EditWhileOffline(pcA, EditedB, editedAgain);
        await EditWhileOffline(pcB, EditedB, after: null);
        await pcB.Sync();
        await pcA.Sync();
        var deletionConflict = await RequireConflict(pcA, channel);
        Require(deletionConflict.Choices.Any(choice => choice.Word is null) &&
            deletionConflict.Choices.Any(choice => choice.Word?.Surface == editedAgain.Surface),
            "削除と編集の候補が揃っていません。");
        await Resolve(pcA, deletionConflict, choice => choice.Word is null);
        await pcB.Sync();
        await pcA.Sync();
        await RequireBoth(pcA, pcB, editedAgain, present: false);
        await RequireBoth(pcA, pcB, EditedB, present: false);
        Require((await pcA.Service.GetCloudStateAsync()).Conflicts.Count == 0 &&
            (await pcB.Service.GetCloudStateAsync()).Conflicts.Count == 0, "削除を選んだ競合が解消されていません。");
        Confirm("編集と削除の競合で削除を選択し、再同期しても復活しない");

        pcA.Transport.LoseResponse = true;
        await pcA.Add(pcA.Primary, Retry);
        var failed = await pcA.Sync();
        Require(failed.Messages.Count != 0 && (await pcA.Service.GetCloudStateAsync()).Messages.Any(
            message => message.Contains("送信待ち", StringComparison.Ordinal)), "応答消失時に再送待ちが維持されません。");
        await pcB.Sync();
        await RequireBoth(pcA, pcB, Retry, present: true);
        await pcA.Sync();
        Require(pcA.Transport.PushAttempts.TakeLast(2).Distinct().Count() == 1 &&
            !(await pcA.Service.GetCloudStateAsync()).Messages.Any(
                message => message.Contains("送信待ち", StringComparison.Ordinal)),
            "同じ不変ファイルの再送として完了しませんでした。");
        await RequireBoth(pcA, pcB, Retry, present: true);
        Confirm("送信成功後の応答消失を再現し、同じ変更IDで重複なしに再試行");

        if (!live)
        {
            await TestDisabledBinding(pcA, pcB, channel);
            await TestConnectionSwitch(root.CreateSubdirectory("google-drive").FullName,
                connectionA.Active!.Id, pcA, pcB, channel);
            await TestSharedDictionaryAcrossConnections(root.CreateSubdirectory("same-dictionary"));
            await TestUnsupportedWord(root.CreateSubdirectory("unsupported-word"));
            await TestIncompleteDictionary(root.CreateSubdirectory("incomplete-dictionary"));
            await TestIncompleteRereads(root.CreateSubdirectory("incomplete-rereads"));
        }
    }

    private static async Task TestDisabledBinding(TestReplica pcA, TestReplica pcB, string channel)
    {
        await EditWhileOffline(pcA, Retry, after: null);
        int sends = pcA.Transport.PushAttempts.Count;
        var disabled = await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, null, includeExisting: false);
        Require(disabled.Bindings.Count == 0, "辞書の同期が解除されていません。");
        await pcA.Sync();
        await pcB.Sync();
        Require(pcA.Transport.PushAttempts.Count == sends && await pcB.Contains(pcB.Primary, Retry),
            "同期を解除している間に削除が送信されました。");

        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: false);
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, Retry, present: false);
        Confirm("同期解除中は送信を停止し、同じ同期名で再開後に送信待ちの削除を反映");
    }

    private static async Task TestConnectionSwitch(string folder, string original, TestReplica pcA, TestReplica pcB, string channel)
    {
        var switched = await pcA.Service.SaveCloudConnectionAsync(CloudBackend.GoogleDrive, folder, "", null);
        Require(switched.Active?.Backend == CloudBackend.GoogleDrive && switched.Bindings.Count == 0,
            "接続先変更後に元の辞書設定が持ち越されました。");
        int sends = pcA.Transport.PushAttempts.Count;
        await pcA.Sync();
        Require(pcA.Transport.PushAttempts.Count == sends, "新しい接続先の未選択辞書が送信されました。");
        await pcA.Service.SetCloudBindingAsync(pcA.Secondary.Id, channel, includeExisting: false);
        await pcA.Add(pcA.Secondary, Drive);
        await pcA.Sync();
        await pcB.Sync();
        Require(!await pcB.Contains(pcB.Primary, Drive), "別の接続先にいるPCへ新しい接続先の単語が届きました。");

        await pcB.Service.SaveCloudConnectionAsync(CloudBackend.GoogleDrive, folder, "", null);
        await pcB.Service.SetCloudBindingAsync(pcB.Secondary.Id, channel, includeExisting: false);
        await pcB.Sync();
        Require(await pcB.Contains(pcB.Secondary, Drive) && !await pcB.Contains(pcB.Secondary, Excluded),
            "切り替え後の選択辞書に開始後の語だけを反映できませんでした。");
        var restored = await pcA.Service.ActivateCloudConnectionAsync(original);
        Require(restored.Active?.Backend == CloudBackend.OneDrive &&
            restored.Bindings.SequenceEqual([new CloudBinding(pcA.Primary.Id, channel)]),
            "元の接続先で辞書設定を復元できませんでした。");
        Confirm("OneDrive・Google Drive用フォルダーを切り替え、接続先別の設定を保持");
    }

    private static async Task TestSharedDictionaryAcrossConnections(DirectoryInfo root)
    {
        string channel = $"試験-{Guid.NewGuid():N}";
        string first = root.CreateSubdirectory("first").FullName;
        string second = root.CreateSubdirectory("second").FullName;
        using var pcA = new TestReplica(root.CreateSubdirectory("pc-a").FullName, ImeKind.Google);
        using var pcB = new TestReplica(root.CreateSubdirectory("pc-b").FullName, ImeKind.Microsoft);
        var firstA = await pcA.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, first, "", null);
        var firstB = await pcB.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, first, "", null);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: true);
        await pcB.Service.SetCloudBindingAsync(pcB.Primary.Id, channel, includeExisting: true);
        await pcA.Add(pcA.Primary, FromA);
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);

        await pcA.Service.SaveCloudConnectionAsync(CloudBackend.GoogleDrive, second, "", null);
        await pcB.Service.SaveCloudConnectionAsync(CloudBackend.GoogleDrive, second, "", null);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: false);
        await pcB.Service.SetCloudBindingAsync(pcB.Secondary.Id, channel, includeExisting: false);
        await pcB.Add(pcB.Secondary, Drive);
        await pcB.Sync();
        await pcA.Sync();
        Require(await pcA.Contains(pcA.Primary, Drive) && !await pcB.Contains(pcB.Secondary, FromA, exact: false),
            "切り替え後に新しい接続先だけのデータを選択辞書へ反映できませんでした。");

        int sends = pcA.Transport.PushAttempts.Count;
        await pcA.Service.ActivateCloudConnectionAsync(firstA.Active!.Id);
        await pcB.Service.ActivateCloudConnectionAsync(firstB.Active!.Id);
        await pcA.Sync();
        await pcB.Sync();
        Require(await pcA.Contains(pcA.Primary, Drive) && !await pcB.Contains(pcB.Primary, Drive, exact: false) &&
            pcA.Transport.PushAttempts.Count == sends,
            "別接続先から受信した語が、戻した接続先へ送信されました。");
        await RequireBoth(pcA, pcB, FromA, present: true);
        Confirm("同じローカル辞書を使う別接続先の語を持ち出さず、元の接続先の語を維持");
    }

    private static async Task TestUnsupportedWord(DirectoryInfo root)
    {
        string channel = $"試験-{Guid.NewGuid():N}";
        string channelId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(channel.ToUpperInvariant()))).ToLowerInvariant();
        string folder = root.CreateSubdirectory("folder").FullName;
        using var pcA = new TestReplica(root.CreateSubdirectory("pc-a").FullName, ImeKind.Google);
        var connection = await pcA.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: true);

        var unsupported = new CloudWord(Excluded.Reading, Excluded.Surface, "g:999", "", "");
        var valid = new CloudWord(Other.Reading, Other.Surface, "g:1", "", "");
        CloudOperation Operation(CloudWord word) => new(Guid.NewGuid(), CloudMerge.InitialWordId(word), [], word);
        var batch = new CloudBatch(Guid.NewGuid(), [Operation(unsupported), Operation(valid)]);
        await CloudStoreFactory.Create(connection.Active!, null).PushAsync(channelId, batch, CancellationToken.None);
        await pcA.Sync();
        Require(await pcA.Contains(pcA.Primary, Other) && !await pcA.Contains(pcA.Primary, Excluded, exact: false),
            "受け入れ対象外の品詞を含む変更で、正常な語の反映が止まりました。");
        Confirm("受入できない品詞と同じバッチに入った正常な語を反映");
    }

    private static async Task TestIncompleteDictionary(DirectoryInfo root)
    {
        const string paused = "一部読取保留";
        const string healthy = "正常辞書";
        string folder = root.CreateSubdirectory("sync-folder").FullName;
        using var pcA = new TestReplica(root.CreateSubdirectory("pc-a").FullName, ImeKind.Google);
        using var pcB = new TestReplica(root.CreateSubdirectory("pc-b").FullName, ImeKind.Microsoft);
        var active = await pcA.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
        await pcB.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, paused, includeExisting: true);
        await pcB.Service.SetCloudBindingAsync(pcB.Primary.Id, paused, includeExisting: true);
        await pcA.Service.SetCloudBindingAsync(pcA.Secondary.Id, healthy, includeExisting: true);
        await pcB.Service.SetCloudBindingAsync(pcB.Secondary.Id, healthy, includeExisting: true);
        await pcA.Add(pcA.Primary, FromA);
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);

        pcA.Transport.Offline = true;
        await pcA.Add(pcA.Primary, Retry);
        await pcA.Sync();
        pcA.Transport.Offline = false;
        int sends = pcA.Transport.PushAttempts.Count;
        pcA.Primary.HiddenFromRead = pcA.Primary.Native(FromA);

        await pcA.Service.ActivateCloudConnectionAsync(null);
        await pcA.Service.ActivateCloudConnectionAsync(active.Active!.Id);
        var state = await pcA.Service.GetCloudStateAsync();
        Require(state.Bindings.Count == 2 && state.Messages.Any(message => message.Contains("読み取れない項目", StringComparison.Ordinal)),
            "部分読み取り中の辞書の設定または保留の案内が維持されません。");
        try
        {
            await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, "別の同期名", includeExisting: true);
            throw new InvalidOperationException("部分読み取り中の辞書を新たに同期対象へ設定できました。");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("読み取れない項目", StringComparison.Ordinal)) { }

        await pcB.Add(pcB.Primary, FromB);
        await pcB.Sync();
        await pcA.Add(pcA.Secondary, Other);
        await pcA.Sync();
        await pcB.Sync();
        Require(pcA.Transport.PushAttempts.Count == sends + 1 && await pcB.Contains(pcB.Secondary, Other),
            "保留中に送信が起きたか、正常辞書の同期が止まりました。");
        Require(await pcB.Contains(pcB.Primary, FromA) && !await pcA.Contains(pcA.Primary, FromB) &&
            !await pcB.Contains(pcB.Primary, Retry), "保留中の辞書で削除、送信または取り込みが起きました。");

        var unlinked = await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, null, includeExisting: false);
        Require(unlinked.Bindings.SequenceEqual([new CloudBinding(pcA.Secondary.Id, healthy)]),
            "部分読み取り中の設定解除ができません。");
        pcA.Primary.HiddenFromRead = null;
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, paused, includeExisting: false);
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);
        await RequireBoth(pcA, pcB, FromB, present: true);
        await RequireBoth(pcA, pcB, Retry, present: true);
        Require(pcA.Transport.PushAttempts.Count == sends + 2, "保留前の送信待ち以外の変更を送信しました。");
        Confirm("部分読み取りの辞書を保留し、正常辞書の同期と設定解除を継続、再開後に既存語を維持");
    }

    private static async Task TestIncompleteRereads(DirectoryInfo root)
    {
        const string channel = "再読込中の保留";
        string folder = root.CreateSubdirectory("sync-folder").FullName;
        using var pcA = new TestReplica(root.CreateSubdirectory("pc-a").FullName, ImeKind.Google);
        using var pcB = new TestReplica(root.CreateSubdirectory("pc-b").FullName, ImeKind.Microsoft);
        await pcA.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
        await pcB.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
        await pcA.Service.SetCloudBindingAsync(pcA.Primary.Id, channel, includeExisting: true);
        await pcB.Service.SetCloudBindingAsync(pcB.Primary.Id, channel, includeExisting: true);
        await pcA.Add(pcA.Primary, FromA);

        pcA.Transport.BeforePull = () => pcA.Primary.HiddenFromRead = pcA.Primary.Native(FromA);
        await pcA.Sync();
        await pcB.Sync();
        Require(pcA.Transport.PushAttempts.Count == 0 && !await pcB.Contains(pcB.Primary, FromA),
            "送信前の再読込が部分読み取りになった辞書の差分を送信しました。");
        pcA.Transport.BeforePull = null;
        pcA.Primary.HiddenFromRead = null;
        await pcA.Sync();
        await pcB.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);

        await pcB.Add(pcB.Primary, FromB);
        await pcB.Sync();
        pcA.Transport.BeforePull = () => pcA.Primary.HiddenFromRead = pcA.Primary.Native(FromA);
        await pcA.Sync();
        var state = await pcA.Service.GetCloudStateAsync();
        Require(!await pcA.Contains(pcA.Primary, FromB) &&
            state.Messages.Any(message => message.Contains("辞書に反映待ち", StringComparison.Ordinal)),
            "反映前の再読込が部分読み取りになった辞書へ変更を適用してしまいました。");
        pcA.Transport.BeforePull = null;
        pcA.Primary.HiddenFromRead = null;
        await pcA.Sync();
        await RequireBoth(pcA, pcB, FromA, present: true);
        await RequireBoth(pcA, pcB, FromB, present: true);
        Confirm("再読込で部分読み取りを検知した場合に送信と反映を保留し、正常化してから再開");
    }

    private static async Task DeleteTemporary(DirectoryInfo directory)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (directory.Exists)
                {
                    directory.Delete(recursive: true);
                }
                return;
            }
            catch (Exception error) when (attempt < 3 && error is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150));
                directory.Refresh();
            }
        }
    }

    private static async Task EditWhileOffline(TestReplica replica, DictionaryWord before, DictionaryWord? after)
    {
        replica.Transport.Offline = true;
        try
        {
            await replica.Edit(replica.Primary, before, after);
            await replica.Sync();
            Require((await replica.Service.GetCloudStateAsync()).Messages.Any(
                message => message.Contains("送信待ち", StringComparison.Ordinal)), "オフラインの変更が送信待ちになりません。");
        }
        finally
        {
            replica.Transport.Offline = false;
        }
    }

    private static async Task<CloudConflict> RequireConflict(TestReplica replica, string channel)
    {
        var conflicts = (await replica.Service.GetCloudStateAsync()).Conflicts;
        Require(conflicts.Count == 1 && conflicts[0].Channel == channel && conflicts[0].Choices.Count == 2,
            $"同じ単語の競合候補を2つ取得できませんでした。競合数 {conflicts.Count}件。");
        return conflicts[0];
    }

    private static Task<CloudSettingsView> Resolve(TestReplica replica, CloudConflict conflict, Func<CloudChoice, bool> match) =>
        replica.Service.ResolveCloudConflictAsync(conflict.Channel, conflict.WordId, conflict.Choices.Single(match).Operation);

    private static async Task RequireBoth(TestReplica pcA, TestReplica pcB, DictionaryWord word, bool present)
    {
        Require(await pcA.Contains(pcA.Primary, word, exact: present) == present &&
            await pcB.Contains(pcB.Primary, word, exact: present) == present,
            $"両PCの辞書を照合できません。検証語 {word.Surface}、期待する登録状態 {present}。");
        Require(!await pcA.Contains(pcA.Secondary, word, exact: false) &&
            !await pcB.Contains(pcB.Secondary, word, exact: false),
            "未選択の辞書が同期先として使われました。");
    }

    private static void Confirm(string test) => Console.WriteLine($"成功　{test}");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static string Redact(string message, string? token) => string.IsNullOrWhiteSpace(token)
        ? message
        : message.Replace(token.Trim(), "[資格情報]", StringComparison.Ordinal);
}
