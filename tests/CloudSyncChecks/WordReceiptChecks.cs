namespace ImeSync;

internal static class WordReceiptChecks
{
    public static async Task RunAsync(DirectoryInfo directory)
    {
        string location = directory.CreateSubdirectory("shared").FullName;
        using var a = new TestReplica(directory.CreateSubdirectory("a").FullName, ImeKind.Microsoft);
        using var b = new TestReplica(directory.CreateSubdirectory("b").FullName, ImeKind.Google);
        foreach (var pc in new[] { a, b })
        {
            await pc.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, location, "", null);
            var google = pc.Primary.Kind == ImeKind.Google ? pc.Primary : pc.Secondary;
            var microsoft = pc.Primary.Kind == ImeKind.Microsoft ? pc.Primary : pc.Secondary;
            await pc.Service.PreviewLinkAsync(google.Id, microsoft.Id);
            await pc.Service.SetLinkAsync(google.Id, microsoft.Id);
            await pc.Service.SetCloudBindingAsync(pc.Primary.Id, "受領記録試験", true);
            await pc.Sync();
        }

        await RoundTrip(a, b, new DictionaryWord("てすとうなみ", "試験雲波", 1));
        await RoundTrip(b, a, new DictionaryWord("てすとかぜ", "試験桐風", 1));
        Console.WriteLine("確認　停止中の相手PCは未確認、両IMEの読み戻し後に時刻つきで登録・削除を確認（両方向）");
    }

    private static async Task RoundTrip(TestReplica sender, TestReplica receiver, DictionaryWord word)
    {
        await sender.Add(sender.Primary, word);
        RequireNotSent(await Read(sender), "present");
        await sender.Sync();
        Require(await Read(sender), "present", "unconfirmed");

        // The receiving dictionary reports a partial snapshot. Its missing row cannot
        // be taken as evidence of an applied addition or deletion.
        receiver.Primary.HiddenFromRead = receiver.Primary.Native(word);
        await receiver.Sync();
        Require(await Read(sender), "present", "unconfirmed");
        receiver.Primary.HiddenFromRead = null;
        await receiver.Sync();
        var received = await Read(sender);
        Require(received, "present", "present");
        if (!await receiver.Contains(receiver.Secondary, word))
        {
            throw new InvalidOperationException("相手PCの連携IMEに語がありません。");
        }

        await sender.Remove(sender.Primary, word);
        RequireNotSent(await Read(sender), "absent");
        await sender.Sync();
        Require(await Read(sender), "absent", "unconfirmed");
        await receiver.Sync();
        Require(await Read(sender), "absent", "absent");
        if (await receiver.Contains(receiver.Secondary, word))
        {
            throw new InvalidOperationException("相手PCの連携IMEに削除した語が残っています。");
        }

        Task<WordSyncStatus> Read(TestReplica pc) =>
            pc.Service.GetWordSyncStatusAsync(pc.Primary.Id, pc.Primary.Native(word));
    }

    private static void RequireNotSent(WordSyncStatus result, string local)
    {
        var cloud = result.Stages.Where(stage => stage.Site == "cloud").ToArray();
        var localRows = result.Stages.Where(stage => stage.Site == "local").ToArray();
        var peerRows = result.Stages.Where(stage => stage.Site == "peer").ToArray();
        if (cloud is not [{ Status: "pending", ConfirmedAt: null }] ||
            localRows.Length != 2 || localRows.Any(stage => stage.Status != local) ||
            peerRows.Length != 2 || peerRows.Any(stage => stage.Status != "unconfirmed"))
        {
            throw new InvalidOperationException("未送信の登録・削除に以前の確認記録を表示しました。");
        }
    }

    private static void Require(WordSyncStatus result, string local, string peer)
    {
        var localRows = result.Stages.Where(stage => stage.Site == "local").ToArray();
        var peerRows = result.Stages.Where(stage => stage.Site == "peer").ToArray();
        var cloudRows = result.Stages.Where(stage => stage.Site == "cloud").ToArray();
        if (localRows.Length != 2 || localRows.Any(stage => stage.Status != local || stage.ConfirmedAt is null) ||
            peerRows.Length != 2 || peerRows.Any(stage => stage.Status != peer || (stage.ConfirmedAt is null) != (peer == "unconfirmed")) ||
            cloudRows is not [{ Status: "stored", ConfirmedAt: not null }])
        {
            throw new InvalidOperationException($"受領記録が辞書に基づく結果と一致しません。{string.Join(", ", result.Stages.Select(stage =>
                $"{stage.Site} {stage.Ime} {stage.Status}"))} {string.Join(", ", result.Messages)}");
        }
    }
}
