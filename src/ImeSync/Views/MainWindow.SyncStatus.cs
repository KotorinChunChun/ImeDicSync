using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class MainWindow
{
    private void RenderSyncDetails()
    {
        StatusSuggestedActions.Children.Clear();
        var id = selected?.Id;
        var local = id is null ? null : state.LocalProgress.GetValueOrDefault(id);
        var cloud = id is null ? null : state.CloudProgress.GetValueOrDefault(id);
        var lines = new List<string>();
        if (selected is { } dictionary) lines.Add($"{ImeName(dictionary.Id.Ime)}「{dictionary.Name}」");
        if (local is not null && id is not null)
        {
            var names = LinkedDictionaries(id).Select(peer => $"{ImeName(peer.Id.Ime)}「{peer.Name}」");
            lines.Add(DescribeProgress("PC内", local) + "　" + string.Join("、", names));
        }
        if (cloud is not null) lines.Add(DescribeProgress("PC間", cloud) + $"　{cloud.Channel}");
        if (local is null && cloud is null && id is not null) lines.Add("同期対象外");
        SelectedSyncDetails.Text = string.Join(Environment.NewLine, lines);
        if (local?.Conflicts > 0) Add("PC内の競合を比較", async () => await OpenLocalSettingsAsync(1));
        if (local?.Routing > 0) Add("送付先を選択", async () => await OpenLocalSettingsAsync(2));
        if (cloud?.Conflicts > 0) Add("PC間の競合を比較", () => OpenCloudAsync(2));
        else if (cloud?.Status == "保留・要確認") Add("PC間の接続を確認", () => OpenCloudAsync(0));
        if (cloud is not null && id is not null)
            Add("単語の到達状況", () => OpenDictionaryActionAsync(new WordSyncStatusWindow(service, id, (WordList.SelectedItem as WordRow)?.Word)));
        if (local?.Status == "辞書の確認待ち" || selected?.ExcludedEntryCount > 0 || statusIssues.Length > 0)
            Add("辞書の保留を確認", () => OpenDictionaryActionAsync(new DictionaryHoldWindow(service, id)));
        if (statusIssues.Length > 0) Add("同期を再確認", SyncNowAsync);

        void Add(string label, Func<Task> action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 4, 4) };
            button.Click += async (_, _) => { StatusDetails.IsOpen = false; await action(); };
            StatusSuggestedActions.Children.Add(button);
        }
    }

    private static string DescribeProgress(string label, DictionarySyncProgress progress)
    {
        string time = progress.CheckedAt?.ToLocalTime().ToString("g") ?? "記録なし";
        string counts = (progress.Pending > 0 ? $"　反映待ち {progress.Pending:N0}件" : "") +
            (progress.Conflicts > 0 ? $"　競合 {progress.Conflicts:N0}件" : "") +
            (progress.Routing > 0 ? $"　送付先待ち {progress.Routing:N0}件" : "");
        return $"{label}　{progress.Status}{counts}　最終確認 {time}";
    }
}
