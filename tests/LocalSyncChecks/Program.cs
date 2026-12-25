namespace ImeSync;

internal static class Program
{
    private static readonly DictionaryId Microsoft = new(ImeKind.Microsoft, "main");
    private static readonly DictionaryId Google = new(ImeKind.Google, "work");
    private static readonly DictionaryId OtherGoogle = new(ImeKind.Google, "home");
    private static readonly DictionaryWord GoogleWord = new("かすみ", "霞墨試験", 1);
    private static readonly DictionaryWord MicrosoftWord = GoogleWord with { PartOfSpeech = 100 };

    private static int Main(string[] args)
    {
        (string Name, Action Check)[] cases =
        [
            ("初回の両方向追加", InitialUnion),
            ("単語の変更検知時刻・再起動・同時編集", WordObservationChecks.Verify),
            ("Googleで削除", DeleteFromGoogle),
            ("Microsoftで削除", DeleteFromMicrosoft),
            ("対象外Google辞書を維持", ExcludedDictionary),
            ("解除済み辞書との共有語を維持", RetainedMicrosoftWord),
            ("一方のGoogle辞書で共有語を削除", DeleteSharedFromGoogle),
            ("共有Microsoft語の外部削除を保留", HoldSharedMicrosoftDeletion),
            ("共有Microsoft語の明示削除を両Googleへ反映", ExplicitlyDeleteSharedMicrosoftWord),
            ("開始後のみ同期する設定", NewWordsOnly),
            ("読めない辞書から削除を伝播しない", UnreadableDictionary),
            ("空欄がある辞書の同期と反映待ちの削除を保留", RetryChecks.HoldIncompleteDictionary),
            ("純正ツール相当の変更を再起動・定期同期で取り込み、読み取り失敗中は削除を保留", RetryChecks.ResumeExternalChanges),
            ("実体が切り替わった辞書から削除を伝播しない", ChangedIdentity),
            ("未対応の品詞は保留", UnsupportedPart),
            ("同期先への書き込み失敗を再起動後に再試行", RetryChecks.Resume),
            ("保存後に再読込が失敗しても再起動後に元で削除した語を復活させない", RetryChecks.ResumeAfterSavedWrite),
            ("Microsoft登録時に読みの英数字を全角にして双方向共有", MicrosoftReadingChecks.AddFromMicrosoft),
            ("Googleでの登録時にMicrosoftに保存された読みで共有を継続", MicrosoftReadingChecks.AddFromGoogle),
            ("旧版の英数字の読みで止まった保留を回復", MicrosoftReadingChecks.RecoverPending),
            ("両IMEの同名同期先作成を再開し、中断中の変更なら旧同期先を保持", DictionaryLifecycleChecks.ResumeNewPeerSync),
            ("辞書の作成・削除を途中から再開", DictionaryLifecycleChecks.ResumeCreateAndDelete),
            ("共有解除した相手の辞書は保持", DictionaryLifecycleChecks.KeepFormerPartner),
            ("未確認の登録を含む辞書だけ確認して削除し、保存済み語を退避", DictionaryLifecycleChecks.DeleteWithUnconfirmedRegistration),
            ("PC内の編集同士の競合", LocalDecisionChecks.ConcurrentEdits),
            ("PC内の編集と削除の競合", LocalDecisionChecks.EditAndDelete),
            ("保留語の共有先を選択", LocalDecisionChecks.Routing),
            ("純正ツールの曖昧な編集を保留", LocalDecisionChecks.AmbiguousNativeEdits),
            ("辞書テキスト取り込みと確認", DictionaryCatalogChecks.ImportPreviewAndApply),
            ("辞書テキスト書き出しと事前確認", DictionaryHoldExportChecks.RunExport),
            ("辞書ごとの保留理由・欠落保護・再開", DictionaryHoldExportChecks.RunHold),
            ("辞書バックアップと選択した単語だけの復元", DictionaryCatalogChecks.BackupAndRestoreSelectedWords),
            ("辞書コピーの原本と削除範囲の保全", DictionaryCatalogChecks.CopyAndDeleteScope),
            ("単体辞書と従来の共有ペアを作成", DictionaryCatalogChecks.StandaloneAndPair),
            ("共有した純正Microsoft追加辞書だけを変換対象にする", MicrosoftProjectionChecks.SelectsOnlySharedExternalDictionaries),
            ("追加辞書または共有先を確認できない場合は変換候補の変更を保留", MicrosoftProjectionChecks.DefersOnlyUnsafeChanges),
            ("既定辞書の既存語と他の共有元にもある語を保持", MicrosoftProjectionChecks.KeepsUnownedDefaultWords),
            ("変換候補用の登録状態を反映記録と辞書の組み合わせで判定", MicrosoftProjectionChecks.ReportsCandidateRegistration),
            ("単語からよみを推定し、手入力したよみは上書きしない", ReadingSuggestionChecks.KeepsTypedReading),
            ("Windowsの機能による読みの推定", ReadingSuggestionChecks.EstimatesWithWindows),
            ("選択した複数行を単語とよみに分ける", SelectionWordsChecks.ParsesSelection),
            ("選択した単語を登録・よみ待ち・登録済みに分ける", SelectionWordsChecks.PlansRegistration),
            ("2つのショートカットに同じキーを割り当てない", SelectionWordsChecks.ProtectsShortcuts),
            ("ATOKの単語ファイルの読み書きと制限", ExternalImeChecks.ReadsAndWritesAtokFiles),
            ("CorvusSKKの学習内容を保ったまま単語を追加・削除", ExternalImeChecks.EditsSkkDictionary),
            ("Mozcの指定した辞書だけを読み書き", ExternalImeChecks.SyncsMozcDatabase),
            ("他のIMEとの追加・削除・保留の判定", ExternalImeChecks.PlansBothDirections),
            ("Google日本語入力の許可した版だけを記録し、別の版では許可扱いにしない", GoogleApprovalChecks.RecordsApprovedVersion),
            ("アンインストールで設定・資格情報・自動起動だけを消し、管理辞書が残る場合は拒否", UninstallChecks.RemovesOnlyAppLeftovers),
            ("Google辞書のバックアップ照合と失敗時の保護", GoogleDiagnosticsChecks.CheckBackup),
            ("Google辞書の読み取り診断と情報の非公開", GoogleDiagnosticsChecks.DiagnoseSyntheticDatabases)
        ];
        if (args is ["--review-fixes"])
            cases = cases.Where(item => item.Check == DictionaryHoldExportChecks.RunHold ||
                item.Check == DictionaryCatalogChecks.BackupAndRestoreSelectedWords).ToArray();
        else if (args.Length > 0) throw new ArgumentException("Unknown test filter.");
        int failures = 0;
        foreach (var (name, check) in cases)
        {
            try
            {
                check();
                Console.WriteLine($"成功　{name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"失敗　{name}　{error.Message}");
            }
        }
        Console.WriteLine($"{cases.Length - failures}/{cases.Length}件 成功");
        return failures == 0 ? 0 : 1;
    }

    private static void InitialUnion()
    {
        var microsoftOnly = MicrosoftWord with { Reading = "すず", Surface = "試験鈴" };
        var plan = Plan([Link(Google)], [Image(Google, GoogleWord), Image(Microsoft, microsoftOnly)]);
        RequireChanges(plan, (Microsoft, new(null, MicrosoftWord)),
            (Google, new(null, microsoftOnly with { PartOfSpeech = 1 })));
        Require(plan.Preview == new LinkPreview(1, 1, 0), "初回プレビューに両側の追加を1件ずつ表示する必要があります。");
        Require(plan.Batch.NextLinks.Single().Pairs.Count == 2, "両側の追加を次回同期の基準に記録する必要があります。");
    }

    private static void DeleteFromGoogle()
    {
        var plan = Plan([LinkedWord(Google)], [Image(Google), Image(Microsoft, MicrosoftWord)]);
        RequireChanges(plan, (Microsoft, new(MicrosoftWord, null)));
        Require(plan.Batch.NextLinks.Single().Pairs.Count == 0, "両側で削除される語の対応を消す必要があります。");
    }

    private static void DeleteFromMicrosoft()
    {
        var plan = Plan([LinkedWord(Google)], [Image(Google, GoogleWord), Image(Microsoft)]);
        RequireChanges(plan, (Google, new(GoogleWord, null)));
    }

    private static void ExcludedDictionary()
    {
        var localOnly = GoogleWord with { Reading = "みけ", Surface = "対象外試験" };
        var plan = Plan([LinkedWord(Google)], [Image(Google, GoogleWord), Image(Microsoft), Image(OtherGoogle, GoogleWord, localOnly)]);
        RequireChanges(plan, (Google, new(GoogleWord, null)));
        Require(plan.Batch.NextLinks.All(link => link.Link.Google != OtherGoogle), "対象外の辞書を接続してはいけません。");
    }

    private static void RetainedMicrosoftWord()
    {
        var detached = new DictionaryLink(OtherGoogle, Microsoft);
        var retained = new RetainedWord(detached, Identity(Microsoft), WordKey.Of(MicrosoftWord));
        var plan = new LocalSyncPlan(new SyncProfile([LinkedWord(Google)], [retained], null),
            [Image(Google), Image(Microsoft, MicrosoftWord), Image(OtherGoogle, GoogleWord)]);
        RequireChanges(plan);
        Require(plan.Batch.NextRetained.Contains(retained), "解除済み辞書と共有するMicrosoft語の保護を続ける必要があります。");
    }

    private static void DeleteSharedFromGoogle()
    {
        var plan = Plan([LinkedWord(Google), LinkedWord(OtherGoogle)],
            [Image(Google), Image(OtherGoogle, GoogleWord), Image(Microsoft, MicrosoftWord)]);
        RequireChanges(plan);
        Require(Pairs(plan, Google).Count == 0, "削除した側のGoogle辞書の所属を外す必要があります。");
        Require(Pairs(plan, OtherGoogle).Count == 1, "別のGoogle辞書の所属を保持する必要があります。");
    }

    private static void HoldSharedMicrosoftDeletion()
    {
        var plan = Plan([LinkedWord(Google), LinkedWord(OtherGoogle)],
            [Image(Google, GoogleWord), Image(OtherGoogle, GoogleWord), Image(Microsoft)]);
        RequireChanges(plan);
        Require(plan.Messages.Any(message => message.Contains("同期対象の語", StringComparison.Ordinal)),
            "共有語の削除を保留した理由を表示する必要があります。");
        Require(plan.Batch.NextLinks.All(link => link.Pairs.Count == 1), "削除先を選ぶまで既存の所属を保持する必要があります。");
    }

    private static void ExplicitlyDeleteSharedMicrosoftWord()
    {
        var plan = new LocalSyncPlan(new SyncProfile([LinkedWord(Google), LinkedWord(OtherGoogle)], [], null),
            [Image(Google, GoogleWord), Image(OtherGoogle, GoogleWord), Image(Microsoft)], (Microsoft, WordKey.Of(MicrosoftWord)));
        RequireChanges(plan, (Google, new(GoogleWord, null)), (OtherGoogle, new(GoogleWord, null)));
        Require(plan.Batch.NextLinks.All(link => link.Pairs.Count == 0), "明示削除した語を両方のリンクから外す必要があります。");
    }

    private static void NewWordsOnly()
    {
        var priorMicrosoft = MicrosoftWord with { Reading = "かぜ", Surface = "初回除外試験" };
        var link = Link(Google) with
        {
            HeldGoogle = [WordKey.Of(GoogleWord)],
            HeldMicrosoft = [WordKey.Of(priorMicrosoft)]
        };
        var initial = Plan([link], [Image(Google, GoogleWord), Image(Microsoft, priorMicrosoft)]);
        RequireChanges(initial);
        Require(initial.Batch.NextLinks.Single().Pairs.Count == 0, "開始時点の単語を同期対象にしない必要があります。");

        var newGoogle = GoogleWord with { Reading = "つき", Surface = "追加月試験" };
        var newMicrosoft = MicrosoftWord with { Reading = "ゆき", Surface = "追加雪試験" };
        var added = Plan(initial.Batch.NextLinks, [Image(Google, GoogleWord, newGoogle), Image(Microsoft, priorMicrosoft, newMicrosoft)]);
        RequireChanges(added, (Microsoft, new(null, newGoogle with { PartOfSpeech = 100 })),
            (Google, new(null, newMicrosoft with { PartOfSpeech = 1 })));
    }

    private static void UnreadableDictionary()
    {
        var fromGoogle = Plan([LinkedWord(Google)], [Image(Google, GoogleWord)]);
        var fromMicrosoft = Plan([LinkedWord(Google)], [Image(Microsoft, MicrosoftWord)]);
        foreach (var plan in new[] { fromGoogle, fromMicrosoft })
        {
            RequireChanges(plan);
            Require(plan.Messages.Count > 0, "読取不能の辞書を保留した理由を表示する必要があります。");
            Require(plan.Batch.NextLinks.Single().Pairs.Count == 1, "読取不能なら既存の対応を維持する必要があります。");
        }
    }

    private static void ChangedIdentity()
    {
        var changedMicrosoft = Image(Microsoft) with { Identity = "another-microsoft-dictionary" };
        var changedGoogle = Image(Google) with { Identity = "another-google-dictionary" };
        var plans = new[]
        {
            Plan([LinkedWord(Google)], [Image(Google, GoogleWord), changedMicrosoft]),
            Plan([LinkedWord(Google)], [Image(Microsoft, MicrosoftWord), changedGoogle])
        };
        foreach (var plan in plans)
        {
            RequireChanges(plan);
            Require(plan.Messages.Count > 0 && plan.Batch.NextLinks.Single().Pairs.Count == 1,
                "実体の違う辞書に切り替わった場合は、既存の対応を維持する必要があります。");
        }
    }

    private static void UnsupportedPart()
    {
        var suppression = GoogleWord with { PartOfSpeech = 44 };
        var plan = Plan([Link(Google)], [Image(Google, suppression), Image(Microsoft)]);
        RequireChanges(plan);
        Require(plan.Preview is { ToGoogle: 0, ToMicrosoft: 0, Skipped: 1 }, "未対応の語をプレビューに表示する必要があります。");
    }

    private static LocalSyncPlan Plan(IReadOnlyList<LinkState> links, IReadOnlyList<ImeDictionary> dictionaries) =>
        new(new SyncProfile(links, [], null), dictionaries);

    private static LinkState Link(DictionaryId google) =>
        new(new DictionaryLink(google, Microsoft), Identity(google), Identity(Microsoft), [], [], []);

    private static LinkState LinkedWord(DictionaryId google) => Link(google) with { Pairs = [new(GoogleWord, MicrosoftWord)] };

    private static string Identity(DictionaryId id) => $"fixture/{id.Ime}/{id.Value}";

    private static ImeDictionary Image(DictionaryId id, params DictionaryWord[] words) =>
        new(id, id.Value, words, Identity(id));

    private static IReadOnlyList<WordPair> Pairs(LocalSyncPlan plan, DictionaryId google) =>
        plan.Batch.NextLinks.Single(link => link.Link.Google == google).Pairs;

    private static void RequireChanges(LocalSyncPlan plan, params (DictionaryId Id, WordChange Change)[] expected)
    {
        var actual = plan.Batch.Updates
            .SelectMany(update => update.Changes.Select(change => (update.Id, Change: change)))
            .ToArray();
        Require(actual.Length == expected.Length && actual.ToHashSet().SetEquals(expected),
            $"予定していない変更があります。期待 {expected.Length}件、実際 {actual.Length}件。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
