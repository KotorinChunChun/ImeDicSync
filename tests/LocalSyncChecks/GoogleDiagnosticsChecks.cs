using System.Text.Json;

namespace ImeSync;

internal static class GoogleDiagnosticsChecks
{
    private const string PrivateMarker = "PRIVATE-SYNTHETIC-GOOGLE-CHECK";

    internal static void CheckBackup()
    {
        var directory = Directory.CreateTempSubdirectory($"{PrivateMarker}-");
        try
        {
            string path = Path.Combine(directory.FullName, "user_dictionary.db");
            byte[] original = Database([GoogleProtoField.Text(1, "よみ"), GoogleProtoField.Text(2, "単語"),
                GoogleProtoField.Bytes(99, new byte[20000])]);
            File.WriteAllBytes(path, original);
            var provider = new GoogleDictionaryProvider(directory.FullName, path);
            var dictionary = provider.Read().Single();
            var before = dictionary.Words.Single();
            var after = before with { Comment = "変更" };

            provider.Apply(dictionary.Id, [new(before, after)]);
            string backup = directory.GetFiles("previous.db", SearchOption.AllDirectories).Single().FullName;
            Require(File.ReadAllBytes(backup).AsSpan().SequenceEqual(original) && provider.HasPendingReload &&
                provider.Read().Single().Words.Single() == after, "変更前の辞書が完全に保存されていません。");

            byte[] changed = File.ReadAllBytes(path);
            byte[] corrupt = changed.ToArray();
            corrupt[^1] ^= 1;
            foreach (byte[] invalid in new byte[][] { changed[..^1], [..changed, 0], corrupt })
            {
                try
                {
                    AtomicFile.Write(backup, stream => stream.Write(invalid),
                        verify: stream => GoogleDictionaryProvider.VerifyBackup(stream, changed));
                    throw new InvalidOperationException("不一致のバックアップを受け入れました。");
                }
                catch (IOException error) when (error.Message.Contains("バックアップ")) { }
                Require(File.ReadAllBytes(backup).AsSpan().SequenceEqual(original) &&
                    !directory.GetFiles("*.tmp", SearchOption.AllDirectories).Any(), "照合失敗後の復旧用ファイルが不正です。");
            }

            directory.GetFiles("reload.pending", SearchOption.AllDirectories).Single().Delete();
            using (var held = File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try
                {
                    provider.Apply(dictionary.Id, [new(after, before)]);
                    throw new InvalidOperationException("バックアップを置換できない状態で保存しました。");
                }
                // Windows は置換先の共有違反をアクセス拒否として返す場合もある。
                catch (IOException error) when ((error.HResult & 0xffff) == 32) { }
                catch (UnauthorizedAccessException error) when ((error.HResult & 0xffff) == 5) { }
            }
            Require(!provider.HasPendingReload && File.ReadAllBytes(path).AsSpan().SequenceEqual(changed) &&
                File.ReadAllBytes(backup).AsSpan().SequenceEqual(original) &&
                !directory.GetFiles("*.tmp", SearchOption.AllDirectories).Any(),
                "バックアップの保存失敗時に辞書、反映待ち、復旧用ファイルの状態が変わりました。");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    internal static void DiagnoseSyntheticDatabases()
    {
        var directory = Directory.CreateTempSubdirectory($"{PrivateMarker}-");
        string path = Path.Combine(directory.FullName, "user_dictionary.db");
        try
        {
            Require(GoogleDictionaryProvider.Diagnose(path).Outcome == "missing", "未作成のDBを区別できません。");
            Check(path, [], "empty");
            var key = GoogleProtoField.Text(1, PrivateMarker);
            var surface = GoogleProtoField.Text(2, PrivateMarker);
            Check(path, Database([key, surface]), "ok");
            var blankRow = Check(path, Database(
                [GoogleProtoField.Text(1, ""), GoogleProtoField.Text(2, ""), GoogleProtoField.Text(4, ""), GoogleProtoField.UInt(5, 1)]), "ok");
            Require(blankRow.ExcludedEntryCount == 0, "純正辞書ツールの空のひな型行で共有が保留されました。");
            var truncated = Check(path, [0x12, 0x7F], "format-error");
            var missingSurface = Check(path, Database([key]), "partial");
            var invalidUtf8 = Check(path, Database([key, GoogleProtoField.Bytes(2, new byte[] { 0xFF })]), "format-error");
            Require(truncated.Stage == "storage" && truncated.ByteOffset is not null &&
                missingSurface.Stage == "entry" && missingSurface.DictionaryIndex == 0 && missingSurface.EntryIndex == 0 &&
                missingSurface.Reason == "empty-surface" && missingSurface.ExcludedEntryCount == 1 &&
                invalidUtf8.Stage == "entry" && invalidUtf8.Reason != missingSurface.Reason,
                "読み取り失敗の箇所や理由を区別できません。");

            CheckPartiallyReadableDatabase(path, directory.FullName, key, surface);

            using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var locked = GoogleDictionaryProvider.Diagnose(path);
            Require(locked.Outcome == "read-error" && locked.HResult is not null, "使用中の辞書を区別できません。");
            EnsureNoPrivateData(locked);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckPartiallyReadableDatabase(string path, string directory, GoogleProtoField key, GoogleProtoField surface)
    {
        var healthyWord = Entry(key, surface);
        var earlierWords = Enumerable.Range(0, 15)
            .Select(index => Entry(GoogleProtoField.Text(1, $"{PrivateMarker}-{index}"), surface)).ToArray();
        var laterReading = $"{PrivateMarker}-after";
        var affected = DictionaryField(5, [
            ..earlierWords, Entry(surface), Entry(GoogleProtoField.Text(1, laterReading), surface),
            Entry(key, GoogleProtoField.Text(2, ""))
        ]);
        GoogleProtoField[] dictionaries =
        [
            DictionaryField(1, healthyWord), DictionaryField(2, healthyWord), DictionaryField(3, healthyWord),
            DictionaryField(4, healthyWord), affected, DictionaryField(6, healthyWord),
            DictionaryField(7, Entry(key))
        ];
        byte[] original = GoogleProtoField.Encode(dictionaries);
        var report = Check(path, original, "partial");
        var affectedField = GoogleProtoField.Parse(original)[4];
        var excludedField = GoogleProtoField.Parse(affectedField.Payload).Where(field => field.Number == 4).ElementAt(15);
        Require(report is
            {
                Stage: "entry", Reason: "empty-reading", ExcludedEntryCount: 3,
                DictionaryIndex: 4, EntryIndex: 15, FieldNumber: 1
            } && report.ByteOffset == affectedField.PayloadOffset + excludedField.PayloadOffset,
            "よみが空の登録語の位置と除外件数が一致しません。");

        var provider = new GoogleDictionaryProvider(directory, path);
        var affectedId = new DictionaryId(ImeKind.Google, "5");
        var healthyId = new DictionaryId(ImeKind.Google, "6");
        var snapshots = provider.Read();
        var affectedSnapshot = snapshots.Single(dictionary => dictionary.Id == affectedId);
        var healthySnapshot = snapshots.Single(dictionary => dictionary.Id == healthyId);
        Require(snapshots.Count == 7 && affectedSnapshot.ExcludedEntryCount == 2 &&
            affectedSnapshot.Words.Count == 16 && affectedSnapshot.Words.Any(word => word.Reading == laterReading) &&
            healthySnapshot.ExcludedEntryCount == 0 && healthySnapshot.Words.Count == 1,
            "対象外の語より後ろにある有効な語・辞書を読み出せません。");
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "辞書の読み取りでファイルが変更されました。");

        var before = healthySnapshot.Words.Single();
        var after = before with { Comment = "fixture-edit" };
        RequireBlocked(() => provider.Apply(affectedId, [new(null, after)]));
        RequireBlocked(() => provider.DeleteDictionary(affectedId));
        Require(!provider.HasPendingReload && File.ReadAllBytes(path).AsSpan().SequenceEqual(original),
            "読み取り専用の辞書に対する操作で保存が始まりました。");
        provider.Apply(healthyId, [new(before, after)]);
        Require(provider.Read().Single(dictionary => dictionary.Id == healthyId).Words.Single() == after,
            "影響のない辞書を編集できません。");
        var updated = GoogleProtoField.Parse(File.ReadAllBytes(path));
        Require(updated[4].Raw.Span.SequenceEqual(dictionaries[4].Raw.Span) &&
            updated[6].Raw.Span.SequenceEqual(dictionaries[6].Raw.Span),
            "影響のない辞書の編集で、除外された登録語を含む辞書のバイト列が変わりました。");

        var invalidUtf8AfterPartial = Check(path, GoogleProtoField.Encode(
            [..dictionaries, DictionaryField(8, Entry(key, GoogleProtoField.Bytes(2, new byte[] { 0xFF })))]), "format-error");
        Require(invalidUtf8AfterPartial is { Reason: "invalid-utf8", DictionaryIndex: 7, EntryIndex: 0 },
            "後続の構造エラーを部分的に読み取れた状態と区別できません。");
    }

    private static void RequireBlocked(Action action)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message == "読み取れない登録語があるため、このGoogle辞書は変更・削除できません。")
        {
            return;
        }
        throw new InvalidOperationException("部分的に読み取った辞書への書き込みが許可されました。");
    }

    private static byte[] Database(GoogleProtoField[] entry) => GoogleProtoField.Encode(
        [DictionaryField(123, Entry(entry))]);

    private static GoogleProtoField Entry(params GoogleProtoField[] fields) =>
        GoogleProtoField.Bytes(4, GoogleProtoField.Encode(fields));

    private static GoogleProtoField DictionaryField(ulong id, params GoogleProtoField[] entries) =>
        GoogleProtoField.Bytes(2, GoogleProtoField.Encode(
    [
        GoogleProtoField.UInt(1, id),
        GoogleProtoField.Text(3, $"{PrivateMarker}-{id}"),
        ..entries
    ]));

    private static GoogleDictionaryDiagnostics Check(string path, byte[] original, string outcome)
    {
        File.WriteAllBytes(path, original);
        var report = GoogleDictionaryProvider.Diagnose(path);
        Require(report.Outcome == outcome && report.DatabaseBytes == original.Length,
            $"診断結果が一致しません。期待値 {outcome}、実際 {report.Outcome}。");
        EnsureNoPrivateData(report);
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "診断で辞書ファイルが変更されました。");
        return report;
    }

    private static void EnsureNoPrivateData(GoogleDictionaryDiagnostics report) =>
        Require(!JsonSerializer.Serialize(report).Contains(PrivateMarker, StringComparison.Ordinal),
            "診断に辞書名、単語またはファイルパスが含まれています。");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
