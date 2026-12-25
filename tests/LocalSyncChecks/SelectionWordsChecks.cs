namespace ImeSync;

internal static class SelectionWordsChecks
{
    public static void ParsesSelection()
    {
        Same(SelectionWords.Parse("測量\r\n\r\n　標定点 \n・基準点\n測量\n"), "測量|", "標定点|", "基準点|");
        Same(SelectionWords.Parse("検査済、\r\nABC\uFFFC"), "検査済|", "ABC|");
        // Two cells are a word and its reading only when one of them is kana.
        Same(SelectionWords.Parse("渡辺\tわたなべ\r\nすずき\t鈴木\r\n佐藤\tサトウ\r\n東京\t大阪"),
            "渡辺|わたなべ", "鈴木|すずき", "佐藤|さとう", "東京|", "大阪|");
        var control = SelectionWords.Parse("前\u0001後\n次");
        Require(control.Skipped == 1 && control.Words.Count == 1, "制御文字を含む行を除きません。");
        Require(SelectionWords.Parse(" \r\n\t").Words.Count == 0, "空の選択から単語を作りました。");
    }

    public static void PlansRegistration()
    {
        string? Estimate(string surface) => surface switch { "測量" => "そくりょう", "基準点" => "きじゅんてん", _ => null };
        foreach (var kind in new[] { ImeKind.Microsoft, ImeKind.Google })
        {
            uint part = SelectionWords.DefaultPart(kind);
            var dictionary = new ImeDictionary(new(kind, "test"), "試験",
                [new("ひょうてい", "標定", part), new("わたなべ", "渡辺", part)], "id");
            var selected = SelectionWords.Parse($"測量\n標定\nXYZ\n渡辺\tわたなべ\n渡辺\tわたべ\n基準点\n{new string('長', 101)}");
            var plan = SelectionWords.Plan(selected, dictionary, Estimate);
            Require(plan.Ready.SequenceEqual([new("そくりょう", "測量", part), new("わたべ", "渡辺", part), new("きじゅんてん", "基準点", part)]),
                "すぐに登録する単語が違います。");
            Require(plan.NeedsReading.SequenceEqual([new SelectedWord("XYZ")]), "よみの入力が必要な単語が違います。");
            Require(plan is { AlreadyRegistered: 2, Skipped: 1 }, "登録済みまたは対象外の件数が違います。");
        }
    }

    public static void ProtectsShortcuts()
    {
        var both = new UserPreferences { Shortcut = QuickRegistrationShortcut.ControlAltJ, SelectionShortcut = QuickRegistrationShortcut.ControlAltJ };
        try { both.Validate(); }
        catch (ArgumentException) { (both with { SelectionShortcut = QuickRegistrationShortcut.ControlAltU }).Validate(); return; }
        throw new InvalidOperationException("2つの操作に同じキーを割り当てられます。");
    }

    private static void Same(SelectedWordSet actual, params string[] expected) =>
        Require(actual.Words.Select(word => $"{word.Surface}|{word.Reading}").SequenceEqual(expected),
            "選択した文字の分け方が違います。" + string.Join(" ", actual.Words));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
