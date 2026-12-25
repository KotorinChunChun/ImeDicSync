using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ImeSync;

/// <summary>Connects ATOK and other IMEs to one of the managed dictionaries.</summary>
internal sealed class ExternalImeWindow : Window
{
    private readonly LocalDictionaryService service;
    private readonly IReadOnlyList<ImeDictionary> dictionaries;
    private readonly TabControl tabs = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private bool busy;

    /// <summary>True if words may have changed, so that the owner has to read them again.</summary>
    public bool Changed { get; private set; }

    public ExternalImeWindow(LocalDictionaryService service, IReadOnlyList<ImeDictionary> dictionaries)
    {
        this.service = service;
        this.dictionaries = dictionaries.Where(item => item.ExcludedEntryCount == 0).ToArray();
        Title = AppInfo.WindowTitle("ATOK・ほかのIME"); Width = 620; Height = 430; MinWidth = 500; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var body = new DockPanel { Margin = new Thickness(14) };
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var close = new Button { Content = "閉じる", IsCancel = true, Padding = new Thickness(10, 4, 10, 4) };
        DockPanel.SetDock(close, Dock.Right); footer.Children.Add(close); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); body.Children.Add(footer); body.Children.Add(tabs); Content = body;
        Closing += (_, args) => args.Cancel = busy;
        Loaded += async (_, _) => await RunAsync(null, () => Task.CompletedTask);
    }

    private async Task RunAsync(string? done, Func<Task> action)
    {
        if (busy) return;
        busy = true; tabs.IsEnabled = false;
        try { await action(); if (done is not null) status.Text = done; }
        catch (Exception error) when (error is not OutOfMemoryException) { status.Text = error.Message; }
        try { Render(await service.GetExternalImesAsync()); }
        catch (Exception error) when (error is not OutOfMemoryException) { status.Text = error.Message; }
        busy = false; tabs.IsEnabled = true;
    }

    private void Render(IReadOnlyList<ExternalImeView> imes)
    {
        int selected = Math.Max(0, tabs.SelectedIndex);
        tabs.Items.Clear();
        foreach (var ime in imes)
        {
            var panel = new StackPanel { Margin = new Thickness(12) };
            if (ime.Link is { } link) RenderLink(panel, ime, link);
            else RenderConnection(panel, ime);
            tabs.Items.Add(new TabItem { Header = ime.Name, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
        }
        if (tabs.Items.Count > 0) tabs.SelectedIndex = Math.Min(selected, tabs.Items.Count - 1);
    }

    private void RenderConnection(StackPanel panel, ExternalImeView ime)
    {
        if (!ime.Status.Installed)
        {
            Text(panel, $"このPCに{ime.Name}が見つかりません。");
            return;
        }
        if (dictionaries.Count == 0)
        {
            Text(panel, "接続できる辞書がありません。");
            return;
        }
        var dictionary = new ComboBox { ItemsSource = dictionaries.Select(Label).ToArray(), SelectedIndex = 0, Padding = new Thickness(6, 4, 6, 4) };
        Field(panel, "同期する辞書", dictionary);
        TextBox? target = null;
        if (ime.Kind == ExternalImeKind.Mozc)
        {
            target = new TextBox { Text = dictionaries[0].Name, Padding = new Thickness(6, 4, 6, 4) };
            Field(panel, "Mozcの辞書名（なければ作成）", target);
            dictionary.SelectionChanged += (_, _) => target.Text = dictionaries[dictionary.SelectedIndex].Name;
        }
        if (ime.Kind == ExternalImeKind.Atok) AtokImport(panel);
        CheckBox? allow = null;
        if (ime.Status.NeedsApproval)
        {
            allow = new CheckBox { Content = $"動作を確認していない {ime.Name} {ime.Status.Version} への書き込みを許可する", Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(allow);
        }
        var counts = Text(panel, "");
        var actions = Actions(panel);
        ExternalImePreview? preview = null;
        var connect = new Button { Content = "同期を始める", IsEnabled = false, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(7, 0, 0, 0) };
        var check = Button(actions, "件数を確認", async () =>
        {
            try
            {
                preview = await service.PreviewExternalImeAsync(ime.Kind, dictionaries[dictionary.SelectedIndex].Id, target?.Text);
                counts.Text = $"{ime.Name}へ {preview.ToIme:N0}語、辞書へ {preview.ToDictionary:N0}語" +
                    (preview.Unsupported > 0 ? $"、対象外 {preview.Unsupported:N0}語" : "");
                Ready();
            }
            catch (Exception error) when (error is not OutOfMemoryException) { status.Text = error.Message; }
        });
        actions.Children.Add(connect);
        connect.Click += async (_, _) =>
        {
            if (preview is not { } seen) return;
            var id = dictionaries[dictionary.SelectedIndex].Id;
            await RunAsync("接続しました。", async () =>
            {
                Changed = true;
                await service.ConnectExternalImeAsync(ime.Kind, id, target?.Text, allow?.IsChecked == true ? ime.Status.Version : null, seen.Fingerprint);
            });
        };
        dictionary.SelectionChanged += (_, _) => Reset();
        if (target is not null) target.TextChanged += (_, _) => Reset();
        if (allow is not null) { allow.Checked += (_, _) => Ready(); allow.Unchecked += (_, _) => Ready(); }

        void Reset() { preview = null; counts.Text = ""; Ready(); }
        void Ready() => connect.IsEnabled = preview is not null && allow?.IsChecked != false;
    }

    private void RenderLink(StackPanel panel, ExternalImeView ime, ExternalImeLink link)
    {
        var dictionary = dictionaries.FirstOrDefault(item => item.Id == link.Dictionary);
        Text(panel, $"{(dictionary is null ? "確認できない辞書" : Label(dictionary))} ⇔ {ime.Name}" +
            (ime.Kind == ExternalImeKind.Mozc ? $"「{link.Target}」" : ""), bold: true);
        Text(panel, $"一致 {link.Base.Count - link.Held.Count:N0}語" + (link.Unsupported > 0 ? $"、対象外 {link.Unsupported:N0}語" : "") +
            (link.ChangedAt is { } changed ? $"　{changed.ToLocalTime():MM/dd HH:mm}" : ""));
        if (link.Problem is { } problem) Text(panel, problem);
        if (link.Held.Count > 0)
        {
            Text(panel, $"{ime.Name}からなくなった単語 {link.Held.Count:N0}語　" +
                string.Join("、", link.Held.Take(5).Select(word => word.Surface)) + (link.Held.Count > 5 ? " ほか" : ""));
            var choices = Actions(panel);
            Button(choices, "辞書からも削除", () => SyncAsync(ime, ExternalDeletionDecision.DeleteFromDictionary));
            Button(choices, $"{ime.Name}へ戻す", () => SyncAsync(ime, ExternalDeletionDecision.ReturnToIme));
        }
        if (ime.Kind == ExternalImeKind.Atok && service.AtokFiles is { } files)
        {
            if (link.PendingAdd > 0) FileRow(panel, $"ATOKへ登録 {link.PendingAdd:N0}語", files.AddPath);
            if (link.PendingRemove > 0) FileRow(panel, $"ATOKから削除 {link.PendingRemove:N0}語", files.RemovePath);
            if (link.PendingAdd + link.PendingRemove > 0)
                Button(Actions(panel), "ATOKに取り込み済みにする", () => RunAsync("記録しました。", () => service.ConfirmExternalHandoverAsync(ime.Kind)));
            AtokImport(panel);
        }
        var actions = Actions(panel);
        Button(actions, "今すぐ同期", () => SyncAsync(ime, ExternalDeletionDecision.Hold));
        Button(actions, "接続を解除", () => RunAsync("解除しました。単語は両方に残っています。", () => service.DisconnectExternalImeAsync(ime.Kind)));
    }

    private Task SyncAsync(ExternalImeView ime, ExternalDeletionDecision decision) => RunAsync("同期しました。", async () =>
    {
        Changed = true;
        await service.SyncExternalImeAsync(ime.Kind, decision);
    });

    private void AtokImport(StackPanel panel)
    {
        if (service.AtokFiles is { } files) FileRow(panel, "ATOKの「単語出力」の保存先（Unicodeで出力）", files.ExportedPath);
    }

    private void FileRow(StackPanel panel, string caption, string path)
    {
        var row = new DockPanel();
        var open = new Button { Content = "フォルダーを開く", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        open.Click += (_, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var process = Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!) { UseShellExecute = true });
        };
        DockPanel.SetDock(open, Dock.Right); row.Children.Add(open);
        var text = new TextBox { Text = path, IsReadOnly = true, Padding = new Thickness(6, 3, 6, 3) };
        AutomationProperties.SetName(text, caption);
        row.Children.Add(text);
        panel.Children.Add(new TextBlock { Text = caption, Margin = new Thickness(0, 0, 0, 3) });
        row.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(row);
    }

    private static string Label(ImeDictionary item) => $"{(item.Id.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{item.Name}」";

    private static TextBlock Text(Panel panel, string text, bool bold = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        panel.Children.Add(block);
        return block;
    }

    private static WrapPanel Actions(Panel panel)
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(actions);
        return actions;
    }

    private static Button Button(Panel panel, string text, Func<Task> action)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(panel.Children.Count == 0 ? 0 : 7, 0, 0, 0) };
        button.Click += async (_, _) => await action();
        panel.Children.Add(button);
        return button;
    }

    private static void Field(Panel panel, string text, System.Windows.Controls.Control control)
    {
        panel.Children.Add(new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 0, 3) });
        control.Margin = new Thickness(0, 0, 0, 10);
        panel.Children.Add(control);
    }
}
