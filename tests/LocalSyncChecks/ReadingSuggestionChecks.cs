using System.Runtime.InteropServices;

namespace ImeSync;

internal static class ReadingSuggestionChecks
{
    public static void KeepsTypedReading()
    {
        var suggestion = new ReadingSuggestion(surface => surface is "" or "ABC" ? null : surface + "のよみ");
        Require(suggestion.Next("測量", "") == "測量のよみ" && suggestion.Active, "空のよみに推定値を入れません。");
        Require(suggestion.Next("測量", "測量のよみ") is null && suggestion.Active, "同じ推定値を入れ直しました。");
        Require(suggestion.Next("測量業務", "測量のよみ") == "測量業務のよみ", "単語の続きに追従しません。");
        Require(suggestion.Next("ABC", "測量業務のよみ") == "" && !suggestion.Active, "前の単語のよみが残りました。");

        suggestion.Next("測量", "");
        suggestion.Release();
        Require(suggestion.Next("測量業務", "測量のよみ") is null && !suggestion.Active, "利用者が確定したよみを書き換えました。");
        Require(suggestion.Next("測量業務", "") == "測量業務のよみ", "よみを消した後に推定を再開しません。");
    }

    public static void EstimatesWithWindows()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyEstimates(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is COMException { HResult: unchecked((int)0x80040111) or unchecked((int)0x80040154) })
            Console.WriteLine("省略　このWindowsには日本語の読みの推定がありません。");
        else if (failure is not null) throw failure;
    }

    private static void VerifyEstimates()
    {
        foreach (var (surface, expected) in new (string, string?)[]
        {
            ("基準点測量", "きじゅんてんそくりょう"), ("クラウド会計", "くらうどかいけい"), ("ヴォルテクス", "ゔぉるてくす"),
            ("佐々木", "ささき"), (" 測量 ", "そくりょう"),
            // A partial reading would look correct at a glance, so nothing is suggested.
            ("SharePoint管理", null), ("第3回", null), ("測量。", null), ("ABC", null), ("", null), (new string('測', 61), null)
        })
        {
            var actual = JapaneseReading.Estimate(surface);
            Require(actual == expected, $"「{surface}」のよみが「{actual}」になりました。");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
