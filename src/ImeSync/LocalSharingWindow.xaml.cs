using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class LocalSharingWindow : Window
{
    private static readonly DictionaryId DefaultMicrosoft = new(ImeKind.Microsoft, "default");
    private readonly LocalDictionaryService service;
    private readonly DictionaryId selected;
    private readonly Dictionary<ImeKind, IReadOnlyList<PartOfSpeech>> parts = new();
    private LocalDictionaryState state;
    private LinkRequest? confirmedLink;
    private IReadOnlyList<DictionaryDeleteTarget>? confirmedDelete;
    private bool rendering = true;
    private bool busy;
    private bool closed;

    private enum LinkMode { Add, Replace, Remove, CreatePeer, CreateReplacementPeer, SameName, ReplaceSameName, IncludeHeld }

    public LocalSharingWindow(LocalDictionaryService service, LocalDictionaryState state, DictionaryId selected, int initialTab = 0, bool includeExisting = true)
    {
        this.service = service;
        this.state = state;
        this.selected = selected;
        InitializeComponent();
        Title = AppInfo.WindowTitle("PC内同期の設定");
        Render();
        SettingsTabs.SelectedIndex = initialTab;
        IncludeExisting.IsChecked = includeExisting;
    }

    public bool Changed { get; private set; }

    private LinkMode Mode => (LinkModePicker.SelectedItem as Option<LinkMode>)?.Value ?? LinkMode.Add;
    private DictionaryId? CurrentPeer => (PartnerList.SelectedItem as Option<DictionaryId>)?.Value;
    private DictionaryId? NewPeer => (PeerPicker.SelectedItem as Option<DictionaryId>)?.Value;
    private DictionaryId? RoutingMicrosoft => selected.Ime == ImeKind.Microsoft ? selected :
        state.Links.FirstOrDefault(item => item.Google == selected)?.Microsoft;

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            foreach (var ime in new[] { ImeKind.Microsoft, ImeKind.Google })
            {
                try
                {
                    parts[ime] = await service.GetPartsOfSpeechAsync(ime);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // The two versions of a word remain visible with numeric part-of-speech codes.
                }
            }
            RenderSelectedConflict();
            if (selected.Ime == ImeKind.Microsoft)
            {
                var path = await service.GetMicrosoftDictionaryPathAsync(selected);
                NativePath.Text = path ?? "";
                NativePathFields.Visibility = VisibleWhen(path is not null);
            }
        });
    }

    private void Render()
    {
        var previousConflictId = (ConflictPicker.SelectedItem as Option<LocalWordConflict>)?.Value.Id;
        var previousPendingId = (PendingPicker.SelectedItem as Option<UnassignedLocalWord>)?.Value.Id;
        rendering = true;
        try
        {
            SelectedDictionaryText.Text = $"{ImeName(selected.Ime)}　{DictionaryName(selected)}";
            RenderPartners();
            RenderConflicts(previousConflictId);
            RenderRouting(previousPendingId);
            bool canDelete = selected != DefaultMicrosoft && state.Dictionaries.Any(item => item.Id == selected);
            DeleteFields.Visibility = VisibleWhen(canDelete);
            DeleteUnavailable.Visibility = VisibleWhen(!canDelete);
        }
        finally
        {
            rendering = false;
        }
        ClearLinkPreview();
        ClearDeletePreview();
        RenderSelectedConflict();
        RenderPendingDestinations();
        UpdateButtons();
    }

    private void RenderPartners()
    {
        var current = state.Links.Where(link => link.Microsoft == selected || link.Google == selected)
            .Select(link => selected.Ime == ImeKind.Microsoft ? link.Google : link.Microsoft)
            .Select(id => new Option<DictionaryId>(id, DictionaryName(id))).OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        PartnerList.ItemsSource = current;
        PartnerList.SelectedIndex = current.Length == 1 ? 0 : -1;
        PartnerList.Visibility = VisibleWhen(current.Length > 0);
        NoPartners.Visibility = VisibleWhen(current.Length == 0);

        var peerIme = selected.Ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft;
        string peerName = ImeName(peerIme);
        NewPeerLabel.Content = $"新しい{peerName}辞書名";
        var operations = new List<Option<LinkMode>>();
        var source = state.Dictionaries.FirstOrDefault(item => item.Id == selected);
        bool canAdd = current.Length == 0 || selected.Ime == ImeKind.Microsoft;
        bool hasDifferentName = source is not null && current.Any(peer => state.Dictionaries.All(item =>
            item.Id != peer.Value || item.Name != source.Name));
        if (canAdd || !hasDifferentName)
            operations.Add(new(LinkMode.SameName, $"{peerName}の同名辞書と同期"));
        if (hasDifferentName)
            operations.Add(new(LinkMode.ReplaceSameName, "選んだ同期先を同名辞書に変更"));
        if (canAdd)
        {
            operations.Add(new(LinkMode.Add, "同期先を追加"));
            operations.Add(new(LinkMode.CreatePeer, $"{peerName}辞書を作成して同期"));
        }
        if (current.Length > 0)
        {
            operations.Add(new(LinkMode.Replace, "選んだ同期先を変更"));
            operations.Add(new(LinkMode.CreateReplacementPeer, $"{peerName}辞書を作成して選んだ同期先を変更"));
            operations.Add(new(LinkMode.Remove, "選んだ同期先を解除"));
            operations.Add(new(LinkMode.IncludeHeld, "除外していた既存語を同期"));
        }
        LinkModePicker.ItemsSource = operations;
        LinkModePicker.SelectedIndex = 0;

        var candidates = state.AvailableLocalPeers(peerIme);
        PeerPicker.ItemsSource = candidates.Select(item => new Option<DictionaryId>(item.Id, DictionaryName(item.Id))).ToArray();
        PeerPicker.SelectedIndex = -1;
        PeerPicker.Visibility = VisibleWhen(candidates.Count > 0);
        NoAvailablePeers.Visibility = VisibleWhen(candidates.Count == 0);
    }

    private void LinkDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (!rendering)
        {
            SetStatus("");
            ClearLinkPreview();
            UpdateButtons();
        }
    }

    private void ClearLinkPreview()
    {
        confirmedLink = null;
        LinkPreviewText.Visibility = Visibility.Collapsed;
    }

    private LinkRequest? ReadLinkRequest()
    {
        bool include = IncludeExisting.IsChecked == true;
        return Mode switch
        {
            LinkMode.SameName => new(Mode, null, null, null, include),
            LinkMode.ReplaceSameName when CurrentPeer is { } previous => new(Mode, null, previous, null, include),
            LinkMode.CreatePeer when NewPeerName.Text.Trim() is { Length: > 0 } name => new(Mode, null, null, name, include),
            LinkMode.CreateReplacementPeer when CurrentPeer is { } previous && NewPeerName.Text.Trim() is { Length: > 0 } name =>
                new(Mode, null, previous, name, include),
            LinkMode.IncludeHeld when CurrentPeer is { } peer => new(Mode, peer, null, null, true),
            LinkMode.Remove when CurrentPeer is { } peer => new(Mode, peer, null, null, false),
            LinkMode.Add when NewPeer is { } peer => new(Mode, peer, null, null, include),
            LinkMode.Replace when CurrentPeer is { } previous && NewPeer is { } peer => new(Mode, peer, previous, null, include),
            _ => null
        };
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (ReadLinkRequest() is not { } request)
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (confirmedLink != request)
            {
                LinkPreviewText.Text = await DescribeLinkAsync(request);
                confirmedLink = request;
                LinkPreviewText.Visibility = Visibility.Visible;
                LinkPreviewText.BringIntoView();
                return;
            }

            ClearLinkPreview();
            var next = request.Mode switch
            {
                LinkMode.CreatePeer or LinkMode.CreateReplacementPeer => await service.CreateNewPeerAsync(
                    selected, request.Name!, request.IncludeExisting, request.Previous),
                LinkMode.SameName or LinkMode.ReplaceSameName => await service.SyncWithSameNamePeerAsync(
                    selected, request.Previous, request.IncludeExisting),
                LinkMode.IncludeHeld => await service.IncludeHeldWordsAsync(selected, request.Peer!),
                LinkMode.Remove => selected.Ime == ImeKind.Google
                    ? await service.RemoveLinkAsync(selected, request.Peer!)
                    : await service.RemoveLinkAsync(request.Peer!, selected),
                _ => await service.SetLocalPeerAsync(selected, request.Peer!, request.Previous, request.IncludeExisting)
            };
            ApplyState(next, request.Mode == LinkMode.Remove ? "同期を解除しました。" : "同期先を保存しました。");
        });
    }

    private async Task<string> DescribeLinkAsync(LinkRequest request)
    {
        string source = DictionaryName(selected);
        string peerIme = ImeName(selected.Ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft);
        var sameName = request.Mode is LinkMode.SameName or LinkMode.ReplaceSameName
            ? await service.PreviewSameNamePeerAsync(selected, request.Previous, request.IncludeExisting)
            : null;
        string peer = sameName?.Name ?? request.Name ?? DictionaryName(request.Peer!);
        if (request.Mode == LinkMode.Remove)
            return $"「{source}」と{peerIme}の「{peer}」の同期を解除します。両方の辞書と登録単語は保持されます。";

        if (request.Mode == LinkMode.IncludeHeld)
        {
            var held = (await service.PreviewHeldWordsAsync(selected, request.Peer!)).Preview;
            return $"「{source}」と{peerIme}「{peer}」で除外していた既存語を同期します。{Environment.NewLine}" +
                $"Google日本語入力へ追加 {held.ToGoogle:N0}件　Microsoft IMEへ追加 {held.ToMicrosoft:N0}件　要確認 {held.Skipped:N0}件";
        }
        bool creating = request.Mode is LinkMode.CreatePeer or LinkMode.CreateReplacementPeer;
        var preview = sameName?.Preview ?? (creating
            ? await service.PreviewNewPeerAsync(selected, peer, request.IncludeExisting, request.Previous)
            : await service.PreviewLocalPeerAsync(selected, request.Peer!, request.Previous, request.IncludeExisting));
        var details = new List<string>
        {
            $"「{source}」と{peerIme}の「{peer}」を同期します。",
            $"Google日本語入力へ追加 {preview.ToGoogle:N0}件　Microsoft IMEへ追加 {preview.ToMicrosoft:N0}件"
        };
        if (creating || sameName?.CreatesPeer == true)
            details.Add($"{peerIme}に「{peer}」を作成します。");
        else if (sameName is not null)
            details.Add(sameName.AlreadyShared ? $"{peerIme}の同名辞書はすでに同期設定済みです。"
                : $"{peerIme}にある同名辞書を使います。");
        if (preview.Skipped > 0)
            details.Add($"要確認・未対応 {preview.Skipped:N0}件");
        if (!request.IncludeExisting && sameName?.AlreadyShared != true)
            details.Add("開始後に変更した単語を同期します。");
        if (request.Previous is { } previous)
            details.Add($"旧同期先「{DictionaryName(previous)}」との同期を解除します。辞書と登録語は保持されます。");
        return string.Join(Environment.NewLine, details);
    }

    private void RenderConflicts(string? preferred)
    {
        var conflicts = state.LocalConflicts.Where(item => item.Link.Google == selected || item.Link.Microsoft == selected)
            .Select(item => new Option<LocalWordConflict>(item,
                $"{item.Original.Microsoft.Surface}　{item.Original.Microsoft.Reading}")).ToArray();
        ConflictPicker.ItemsSource = conflicts;
        ConflictPicker.SelectedItem = conflicts.FirstOrDefault(item => item.Value.Id == preferred) ?? conflicts.FirstOrDefault();
        ConflictsTab.Header = conflicts.Length == 0 ? "競合" : $"競合 ({conflicts.Length})";
        ConflictFields.Visibility = VisibleWhen(conflicts.Length > 0);
        NoConflicts.Visibility = VisibleWhen(conflicts.Length == 0);
    }

    private void Conflict_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering)
        {
            RenderSelectedConflict();
            UpdateButtons();
        }
    }

    private void RenderSelectedConflict()
    {
        if (ConflictPicker.SelectedItem is not Option<LocalWordConflict> choice)
        {
            return;
        }
        var item = choice.Value;
        ConflictOriginal.Text = $"変更前　{item.Original.Microsoft.Surface}（{item.Original.Microsoft.Reading}）";
        MicrosoftConflictName.Text = $"Microsoft IME　{DictionaryName(item.Link.Microsoft)}";
        GoogleConflictName.Text = $"Google日本語入力　{DictionaryName(item.Link.Google)}";
        MicrosoftConflictText.Text = DescribeWord(ImeKind.Microsoft, item.Microsoft);
        GoogleConflictText.Text = DescribeWord(ImeKind.Google, item.Google);
        KeepMicrosoft.Content = item.Microsoft is null ? "Microsoft IMEの削除を採用" : "Microsoft IME案を採用";
        KeepGoogle.Content = item.Google is null ? "Google日本語入力の削除を採用" : "Google日本語入力案を採用";
    }

    private string DescribeWord(ImeKind ime, DictionaryWord? word)
    {
        if (word is null)
        {
            return "削除";
        }
        string part = parts.TryGetValue(ime, out var table)
            ? table.FirstOrDefault(item => item.Code == word.PartOfSpeech)?.Name ?? $"品詞 {word.PartOfSpeech}"
            : $"品詞 {word.PartOfSpeech}";
        return $"{word.Surface}（{word.Reading}）　{part}" +
            (word.Comment.Length == 0 ? "" : $"{Environment.NewLine}{word.Comment}") +
            (word.Variant.Length == 0 ? "" : $"{Environment.NewLine}属性　{word.Variant}");
    }

    private async void KeepMicrosoft_Click(object sender, RoutedEventArgs e) => await ResolveAsync(ImeKind.Microsoft);
    private async void KeepGoogle_Click(object sender, RoutedEventArgs e) => await ResolveAsync(ImeKind.Google);

    private Task ResolveAsync(ImeKind keep) =>
        ConflictPicker.SelectedItem is not Option<LocalWordConflict> choice ? Task.CompletedTask : RunAsync(async () =>
        {
            var next = await service.ResolveLocalConflictAsync(choice.Value.Id, keep);
            ApplyState(next, "競合の結果を保存しました。");
        });

    private void RenderRouting(string? preferred)
    {
        var microsoft = RoutingMicrosoft;
        var destinations = state.Links.Where(item => item.Microsoft == microsoft).Select(item => item.Google).ToArray();
        bool canRoute = microsoft is not null && destinations.Length > 1;
        RoutingFields.Visibility = VisibleWhen(canRoute);
        NoRouting.Visibility = VisibleWhen(!canRoute);
        if (!canRoute)
        {
            RoutingTab.Header = "送付先の保留";
            return;
        }
        RoutingScope.Text = $"Microsoft IME　{DictionaryName(microsoft!)}";
        var pending = state.UnassignedWords.Where(item => item.Microsoft == microsoft).Select(item =>
            new Option<UnassignedLocalWord>(item, $"{item.Word.Surface}　{item.Word.Reading}")).ToArray();
        PendingPicker.ItemsSource = pending;
        PendingPicker.SelectedItem = pending.FirstOrDefault(item => item.Value.Id == preferred) ?? pending.FirstOrDefault();
        PendingFields.Visibility = VisibleWhen(pending.Length > 0);
        NoPendingWords.Visibility = VisibleWhen(pending.Length == 0);
        RoutingTab.Header = pending.Length == 0 ? "送付先の保留" : $"送付先の保留 ({pending.Length})";
        var options = new Option<DictionaryId?>[] { new(null, "毎回選ぶ") }.Concat(destinations
            .Select(id => new Option<DictionaryId?>(id, DictionaryName(id)))
            .OrderBy(item => item.Name, StringComparer.CurrentCulture)).ToArray();
        var current = state.DefaultGoogleDestinations.FirstOrDefault(item => item.Microsoft == microsoft)?.Google;
        DefaultPicker.ItemsSource = options;
        DefaultPicker.SelectedItem = options.FirstOrDefault(item => item.Value == current) ?? options[0];
    }

    private void Pending_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering)
        {
            SetStatus("");
            RenderPendingDestinations();
            UpdateButtons();
        }
    }

    private void RenderPendingDestinations()
    {
        if (PendingPicker.SelectedItem is not Option<UnassignedLocalWord> choice)
        {
            RoutePicker.ItemsSource = null;
            return;
        }
        RoutePicker.ItemsSource = choice.Value.GoogleDestinations
            .Select(id => new Option<DictionaryId>(id, DictionaryName(id))).OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        RoutePicker.SelectedIndex = -1;
    }

    private void Route_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering)
        {
            UpdateButtons();
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (PendingPicker.SelectedItem is Option<UnassignedLocalWord> word &&
            RoutePicker.SelectedItem is Option<DictionaryId> destination)
        {
            await RunAsync(async () => ApplyState(await service.RouteLocalWordAsync(word.Value.Id, destination.Value), "選んだ辞書に送付しました。"));
        }
    }

    private async void Default_Click(object sender, RoutedEventArgs e)
    {
        if (RoutingMicrosoft is { } microsoft && DefaultPicker.SelectedItem is Option<DictionaryId?> destination)
        {
            await RunAsync(async () => ApplyState(await service.SetDefaultLocalDestinationAsync(microsoft, destination.Value), "既定の送付先を保存しました。"));
        }
    }

    private async void OpenTool_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(async () =>
        {
            await service.OpenMicrosoftToolAsync();
            SetStatus("Microsoft IME辞書ツールを開きました。");
        });

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (NativePath.Text.Length > 0)
            {
                Clipboard.SetText(NativePath.Text);
                SetStatus("辞書ファイルのパスをコピーしました。");
            }
        }
        catch (ExternalException error)
        {
            SetStatus(error.Message, issue: true);
        }
    }

    private void DeleteDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (!rendering)
        {
            ClearDeletePreview();
            SetStatus("");
            UpdateButtons();
        }
    }

    private void ClearDeletePreview()
    {
        confirmedDelete = null;
        DeletePreviewText.Visibility = Visibility.Collapsed;
    }

    private async void DeleteDictionary_Click(object sender, RoutedEventArgs e)
    {
        bool includeCompanion = IncludeCompanion.IsChecked == true;
        await RunAsync(async () =>
        {
            if (confirmedDelete is not { } targets)
            {
                confirmedDelete = await service.PreviewDeleteDictionaryAsync(selected, includeCompanion);
                DeletePreviewText.Text = string.Join(Environment.NewLine, confirmedDelete.Select(item =>
                    $"{ImeName(item.Id.Ime)}　{item.Name}　{item.WordCount:N0}語{item.PendingDescription}").Append("取り込み元の .dic ファイルは保持されます。"));
                DeletePreviewText.Visibility = Visibility.Visible;
                DeletePreviewText.BringIntoView();
                return;
            }

            ClearDeletePreview();
            var next = await service.DeleteDictionaryAsync(selected, includeCompanion, targets);
            if (next.Dictionaries.Any(item => item.Id == selected))
            {
                throw new InvalidOperationException(next.Messages.FirstOrDefault() ?? "辞書の削除を確認できませんでした。");
            }
            ApplyState(next, "辞書を削除しました。");
            closed = true;
        });
        if (closed)
        {
            DialogResult = true;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(async () =>
        {
            state = await service.RefreshAsync();
            Render();
            SetStatus(state.Messages.FirstOrDefault() ?? "再読込しました。", issue: state.Messages.Count > 0);
        });

    private void ApplyState(LocalDictionaryState next, string status)
    {
        state = next;
        Changed = true;
        Render();
        SetStatus(next.Messages.Count > 0 ? next.Messages[0] : status, issue: next.Messages.Count > 0);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closed)
        {
            return;
        }
        busy = true;
        SetStatus("");
        UpdateButtons();
        try
        {
            await action();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus(error.Message, issue: true);
        }
        finally
        {
            busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        if (rendering)
        {
            return;
        }
        SettingsTabs.IsEnabled = !busy;
        CloseButton.IsEnabled = RefreshButton.IsEnabled = !busy;
        bool creating = Mode is LinkMode.CreatePeer or LinkMode.CreateReplacementPeer;
        bool removing = Mode == LinkMode.Remove;
        bool sameName = Mode is LinkMode.SameName or LinkMode.ReplaceSameName;
        PeerFields.Visibility = VisibleWhen(!creating && !removing && !sameName);
        NewPeerFields.Visibility = VisibleWhen(creating);
        IncludeExisting.Visibility = VisibleWhen(!removing && Mode != LinkMode.IncludeHeld);
        LinkButton.IsEnabled = !busy && ReadLinkRequest() is not null;
        LinkButton.Content = confirmedLink is null ? removing ? "解除内容を確認" : "反映件数を確認"
            : removing ? "同期を解除" : "同期する";
        KeepGoogle.IsEnabled = KeepMicrosoft.IsEnabled = !busy && ConflictPicker.SelectedItem is not null;
        SendButton.IsEnabled = !busy && PendingPicker.SelectedItem is not null && RoutePicker.SelectedItem is not null;
        var current = state.DefaultGoogleDestinations.FirstOrDefault(item => item.Microsoft == RoutingMicrosoft)?.Google;
        var destination = (DefaultPicker.SelectedItem as Option<DictionaryId?>)?.Value;
        SaveDefault.IsEnabled = !busy && DefaultPicker.SelectedItem is not null && destination != current;
        DefaultHint.Visibility = VisibleWhen(SaveDefault.IsEnabled && destination is not null && PendingPicker.Items.Count > 0);
        DeleteDictionary.IsEnabled = !busy;
        DeleteDictionary.Content = confirmedDelete is null ? "削除対象を確認" : "辞書を削除する";
    }

    private void SetStatus(string text, bool issue = false)
    {
        Status.Text = text;
        Status.Visibility = VisibleWhen(text.Length > 0);
        Status.SetResourceReference(ForegroundProperty, issue ? "DictionaryDialogIssue" : "DictionaryDialogMuted");
    }

    private string DictionaryName(DictionaryId id)
    {
        var model = state.Dictionaries.FirstOrDefault(item => item.Id == id);
        if (model is null)
        {
            return $"{ImeName(id.Ime)}の辞書（読込待ち）";
        }
        return state.Dictionaries.Count(item => item.Id.Ime == id.Ime && item.Name == model.Name) == 1
            ? model.Name : $"{model.Name}（{model.Id.Value}）";
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = busy;

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string ImeName(ImeKind ime) => ime == ImeKind.Google ? "Google日本語入力" : "Microsoft IME";
    private sealed record Option<T>(T Value, string Name);
    private sealed record LinkRequest(LinkMode Mode, DictionaryId? Peer, DictionaryId? Previous, string? Name, bool IncludeExisting);
}
