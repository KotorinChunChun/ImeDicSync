using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ImeSync;

internal partial class MainWindow : Window
{
    private static readonly DictionaryId DefaultMicrosoftDictionary = new(ImeKind.Microsoft, "default");
    private readonly LocalDictionaryService service;
    private readonly DispatcherTimer timer;
    private readonly Dictionary<ImeKind, IReadOnlyList<PartOfSpeech>> parts = new();
    private readonly Dictionary<ImeKind, DictionaryId> selectedByIme = new();
    private readonly Dictionary<DictionaryId, DictionaryDraft> drafts = new();
    private LocalDictionaryState state = new([], [], []);
    private ImeDictionary? selected;
    private DictionaryWord? editingWord;
    private TextBox? composingField;
    private TaskCompletionSource<bool>? confirmation;
    private Task? initialization;
    private string actionStatus = "辞書を読み込んでいます…";
    private string[] statusIssues = [];
    private bool pendingPartAdvance;
    private bool dictionaryDialogOpen;
    private bool dialogSyncInProgress;
    private CloudWindow? openCloudWindow;
    private bool busy;
    private bool rendering = true;
    private bool closed;

    public MainWindow(LocalDictionaryService service)
    {
        this.service = service;
        InitializeComponent();
        Title = AppInfo.WindowTitle("辞書管理");
        var compositionStart = new TextCompositionEventHandler(Registration_CompositionStarted);
        WordEntryPanel.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, compositionStart, handledEventsToo: true);
        WordEntryPanel.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, compositionStart, handledEventsToo: true);
        WordEntryPanel.AddHandler(TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler(Registration_CompositionCompleted), handledEventsToo: true);
        ReadingAutoFill.Attach(SurfaceInput, ReadingInput, ReadingCaption, () => editingWord is null);
        timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        timer.Tick += AutoSync_Tick;
        rendering = false;
        UpdateActions();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await InitializeAsync();

    internal Task InitializeAsync() => initialization ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        await LoadPreferencesAsync();
        await RunStateActionAsync("辞書を読み込んでいます…", "辞書を読み込みました", service.SyncLocalAsync);
        if (!closed)
        {
            timer.Start();
        }
    }

    internal string? ManagementStopBlockReason()
    {
        if (initialization is not { IsCompleted: true } || !CanSyncFromTray || registeringSelection || dictionaryDialogOpen || confirmation != null)
            return "辞書の処理が終わってから終了してください。";
        if (composingField != null || HasUnsavedWordInput() || drafts.Any(pair =>
            pair.Key != selected?.Id && state.Dictionaries.Any(d => d.Id == pair.Key && d.Identity == pair.Value.Identity)
            && pair.Value.HasChanges))
            return "入力中の単語を保存するか、入力を取り消してください。";
        return null;
    }

    internal void HideToTray()
    {
        if (confirmation is not null)
        {
            FinishConfirmation(false);
        }
        StatusDetails.IsOpen = false;
        PartInput.IsDropDownOpen = false;
        Hide();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        timer.Stop();
        closed = true;
        confirmation?.TrySetResult(false);
    }

    private async void AutoSync_Tick(object? sender, EventArgs e)
    {
        if (dialogSyncInProgress || closed || busy && !dictionaryDialogOpen)
        {
            return;
        }

        dialogSyncInProgress = true;
        PublishTrayStatus();
        try
        {
            var next = await service.AutoSyncAsync();
            if (openCloudWindow is { } cloudWindow) await cloudWindow.RefreshAfterAutomaticSyncAsync();
            if (!closed && !busy && composingField is null)
                await RenderStateAsync(next);
            else if (!closed && dictionaryDialogOpen)
                ShowStatusDetails(next.Messages);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!closed)
            {
                ShowStatusDetails(state.Messages.Prepend(error.Message));
            }
        }
        finally
        {
            dialogSyncInProgress = false;
            PublishTrayStatus();
        }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) =>
        await RunStateActionAsync("辞書を読み込んでいます…", "辞書を読み込みました", service.RefreshAsync);

    private async void OpenGoogleTool_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("Google辞書ツールを開いています…", async () =>
        {
            await service.OpenGoogleToolAsync();
            return "Google辞書ツールを開きました";
        });

    private async void OpenMicrosoftTool_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("Microsoft IMEの辞書ツールを開いています…", async () =>
        {
            await service.OpenMicrosoftToolAsync();
            return "Microsoft IMEの辞書ツールを開きました";
        });

    private async void AddDictionary_Click(object sender, RoutedEventArgs e) =>
        await RunActionAsync("辞書の追加設定を開いています…", async () =>
        {
            var window = new AddDictionaryWindow(service, await service.RefreshAsync(), ShownIme, selected?.Id) { Owner = this };
            if (ShowDictionaryDialog(window) != true || window.Result is not { } next)
            {
                return null;
            }

            await RenderStateAsync(next);
            if (window.ResultDictionary is { } id)
            {
                selectedByIme[id.Ime] = id;
                if (id.Ime != ShownIme)
                {
                    ImeTabs.SelectedItem = id.Ime == ImeKind.Google ? GoogleTab : MicrosoftTab;
                }
                else if (selected?.Id != id)
                {
                    SaveDictionaryDraft();
                    RenderImeDictionaries();
                }
            }
            return window.ResultMessage;
        });

    private async void ToggleSharingSettings_Click(object sender, RoutedEventArgs e) => await OpenLocalSettingsAsync(0);

    private async Task OpenLocalSettingsAsync(int tab)
    {
        if (selected is not { } dictionary)
        {
            return;
        }

        await RunActionAsync("同期設定を開いています…", async () =>
        {
            var window = new LocalSharingWindow(service, await service.RefreshAsync(), dictionary.Id, tab, userPreferences.IncludeExistingWords) { Owner = this };
            ShowDictionaryDialog(window);
            await RenderStateAsync(await service.RefreshAsync());
            return window.Changed ? "辞書の設定を保存しました" : null;
        });
    }

    private static DictionaryId[] CurrentPeerIds(LocalDictionaryState snapshot, DictionaryId source) =>
        snapshot.Links.Where(link => link.Google == source || link.Microsoft == source)
            .Select(link => link.Google == source ? link.Microsoft : link.Google).ToArray();

    private static string PeerButtonName(ImeKind source) => source == ImeKind.Google ? "MS IME" : "Google";

    private async void SyncSameName_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { ExcludedEntryCount: 0 } dictionary)
        {
            return;
        }

        string peerName = ImeName(dictionary.Id.Ime == ImeKind.Google ? ImeKind.Microsoft : ImeKind.Google);
        await RunActionAsync("同期する辞書を確認しています…", async () =>
        {
            var current = await service.RefreshAsync();
            if (!current.Dictionaries.Any(item => item.Id == dictionary.Id && item.Identity == dictionary.Identity && item.Name == dictionary.Name))
            {
                throw new InvalidOperationException("選択した辞書が変わりました。辞書を再読込してください。");
            }

            var peers = CurrentPeerIds(current, dictionary.Id);
            if (peers.Length > 1)
            {
                throw new InvalidOperationException("同期先が複数あります。同期設定で変更する辞書を選んでください。");
            }

            DictionaryId? former = null;
            ImeDictionary? formerDictionary = null;
            if (peers.SingleOrDefault() is { } peer)
            {
                formerDictionary = current.Dictionaries.SingleOrDefault(item => item.Id == peer)
                    ?? throw new InvalidOperationException("現在の同期先を確認できません。同期設定を確認してください。");
                if (!string.Equals(formerDictionary.Name, dictionary.Name, StringComparison.Ordinal))
                {
                    former = peer;
                }
            }

            var preview = await service.PreviewSameNamePeerAsync(dictionary.Id, former, includeExisting: true);
            if (preview.AlreadyShared && former is null)
            {
                await RenderStateAsync(current);
                return $"{peerName}の同名辞書と同期中です";
            }

            var details = new List<string>
            {
                preview.CreatesPeer
                    ? $"{peerName}に「{preview.Name}」を作り、双方向で同期します。"
                    : $"{peerName}の「{preview.Name}」と双方向で同期します。",
                $"Google日本語入力に追加　{preview.Preview.ToGoogle:N0}語",
                $"Microsoft IMEに追加　{preview.Preview.ToMicrosoft:N0}語"
            };
            if (preview.Preview.Skipped > 0)
            {
                details.Add($"要確認・未対応　{preview.Preview.Skipped:N0}件");
            }
            if (former is not null)
            {
                details.Add($"旧同期先「{formerDictionary!.Name}」の辞書と登録語を保持し、同期先を切り替えます。");
            }
            details.Add("以下をオフにすると、開始後の変更だけを同期します（初回追加 0語）。");
            if (!await ShowDictionaryConfirmationAsync($"{peerName}と同期", string.Join(Environment.NewLine, details),
                    "同期する", "登録済みの単語も同期する", companionChecked: userPreferences.IncludeExistingWords))
            {
                return null;
            }

            bool includeExisting = ConfirmCompanion.IsChecked == true;
            if (!includeExisting)
            {
                var currentPreview = await service.PreviewSameNamePeerAsync(dictionary.Id, former, includeExisting: false);
                if (currentPreview with { Preview = preview.Preview } != preview)
                    throw new InvalidOperationException("同期先が変更されました。もう一度確認してください。");
            }
            var next = await service.SyncWithSameNamePeerAsync(dictionary.Id, former, includeExisting);
            await RenderStateAsync(next);
            return next.LocalSharedDictionaries.Contains(dictionary.Id) ? $"{peerName}の同名辞書と同期しました" : "同期設定を保存しました";
        });
    }

    private async void DeleteDictionaryDirect_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { ExcludedEntryCount: 0 } dictionary || dictionary.Id == DefaultMicrosoftDictionary)
        {
            return;
        }

        await RunActionAsync("削除する辞書を確認しています…", async () =>
        {
            var targets = await service.PreviewDeleteDictionaryAsync(dictionary.Id, includeLinkedCompanion: false);
            var target = targets.Single();
            IReadOnlyList<DictionaryDeleteTarget>? pairedTargets = null;
            if (state.Links.Any(link => link.Microsoft == dictionary.Id || link.Google == dictionary.Id))
            {
                try
                {
                    var paired = await service.PreviewDeleteDictionaryAsync(dictionary.Id, includeLinkedCompanion: true);
                    if (paired.Count == 2 && paired[0] == target)
                    {
                        pairedTargets = paired;
                    }
                }
                catch (InvalidOperationException)
                {
                    // A missing or unreadable companion cannot be offered for deletion.
                }
            }

            string summary = $"{DescribeDeleteTarget(target)}を削除します。";
            string? optional = pairedTargets is null ? null : $"{DescribeDeleteTarget(pairedTargets[1])}も削除する";
            if (!await ShowDictionaryConfirmationAsync("辞書を削除", summary, "削除する", optional))
            {
                return null;
            }

            bool includeCompanion = pairedTargets is not null && ConfirmCompanion.IsChecked == true;
            var next = await service.DeleteDictionaryAsync(dictionary.Id, includeCompanion,
                includeCompanion ? pairedTargets! : targets);
            if (next.Dictionaries.Any(item => item.Id == dictionary.Id))
            {
                throw new InvalidOperationException(next.Messages.FirstOrDefault() ?? "辞書の削除を確認できませんでした。");
            }
            await RenderStateAsync(next);
            return "辞書を削除しました";
        });
    }

    private static string DescribeDeleteTarget(DictionaryDeleteTarget target) =>
        $"{ImeName(target.Id.Ime)}「{target.Name}」（{target.WordCount:N0}語{target.PendingDescription}）";

    private async Task<bool> ShowDictionaryConfirmationAsync(string title, string message, string buttonText,
        string? companion = null, bool companionChecked = false)
    {
        dictionaryDialogOpen = true;
        try
        {
            return await ShowConfirmationAsync(title, message, buttonText, companion, companionChecked);
        }
        finally
        {
            dictionaryDialogOpen = false;
        }
    }

    private bool? ShowDictionaryDialog(Window window)
    {
        dictionaryDialogOpen = true;
        try
        {
            return window.ShowDialog();
        }
        finally
        {
            dictionaryDialogOpen = false;
        }
    }

    private async void Cloud_Click(object sender, RoutedEventArgs e) => await OpenCloudAsync(0);

    private Task OpenCloudAsync(int tab) =>
        RunActionAsync("PC間同期の設定を開いています…", async () =>
        {
            openCloudWindow = new CloudWindow(service, tab, userPreferences.IncludeExistingWords) { Owner = this };
            try { ShowDictionaryDialog(openCloudWindow); }
            finally { openCloudWindow = null; }
            await RenderStateAsync(await service.RefreshAsync());
            return null;
        });

    private void DictionaryActions_Click(object sender, RoutedEventArgs e)
    {
        var menu = DictionaryActionsButton.ContextMenu;
        menu.PlacementTarget = DictionaryActionsButton;
        WordStatusMenuItem.IsEnabled = selected is not null;
        BulkPartMenuItem.IsEnabled = selected is { ExcludedEntryCount: 0 } && WordList.SelectedItems.Count > 0;
        UndoWordMenuItem.IsEnabled = lastWordEdit is not null;
        BackupMenuItem.IsEnabled = selected is not null;
        ExportMenuItem.IsEnabled = selected is { ExcludedEntryCount: 0 };
        menu.IsOpen = true;
    }

    private async void WordSyncStatus_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } dictionary)
        {
            await OpenDictionaryActionAsync(new WordSyncStatusWindow(service, dictionary.Id, (WordList.SelectedItem as WordRow)?.Word));
        }
    }

    private async void DictionaryBackup_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } dictionary)
        {
            await OpenDictionaryActionAsync(new DictionaryBackupWindow(service, dictionary.Id));
        }
    }

    private async void DictionaryHold_Click(object sender, RoutedEventArgs e) =>
        await OpenDictionaryActionAsync(new DictionaryHoldWindow(service, selected?.Id));

    private async void DictionaryExport_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } dictionary)
        {
            await OpenDictionaryActionAsync(new DictionaryExportWindow(service, dictionary.Id));
        }
    }

    private Task OpenDictionaryActionAsync(Window dialog) => RunActionAsync("辞書の操作を開いています…", async () =>
    {
        dialog.Owner = this;
        ShowDictionaryDialog(dialog);
        await RenderStateAsync(await service.RefreshAsync());
        return null;
    });

    private async void Sync_Click(object sender, RoutedEventArgs e) => await SyncNowAsync();

    internal Task SyncNowAsync() =>
        RunStateActionAsync("同期しています…", "同期を確認しました", service.SyncAsync);

    internal bool CanSyncFromTray => !busy && !closed && !dialogSyncInProgress;

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (busy || selected is not { ExcludedEntryCount: 0 } || WordList.SelectedItems.Count != 1 || WordList.SelectedItem is not WordRow row ||
            PartInput.Items.OfType<PartOfSpeech>().FirstOrDefault(part => part.Code == row.Word.PartOfSpeech) is not { } partChoice)
        {
            return;
        }

        if (editingWord == row.Word) { ReadingInput.Focus(); return; }
        if (HasUnsavedWordInput())
        {
            var choice = ChoiceWindow.Select(this, "未保存の入力", "入力中の内容を保存してから、選んだ単語を編集できます。",
                "保存して移動", "破棄して移動");
            if (choice is null) return;
            if (choice == 0)
            {
                if (!CanRegister()) { SetStatus("よみと単語を入力してから保存してください"); return; }
                await RegisterAsync();
                if (HasUnsavedWordInput()) return;
            }
        }
        editingWord = row.Word;
        ReadingInput.Text = row.Reading;
        SurfaceInput.Text = row.Surface;
        CommentInput.Text = row.Comment;
        PartInput.SelectedItem = partChoice;
        RegisterButton.Content = "変更を保存";
        CancelEditButton.Visibility = Visibility.Visible;
        UpdateActions();
        ReadingInput.Focus();
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e) => ResetWordEntry();

    private void ResetWordEntry()
    {
        editingWord = null;
        ReadingInput.Clear();
        SurfaceInput.Clear();
        CommentInput.Clear();
        RegisterButton.Content = "登録";
        CancelEditButton.Visibility = Visibility.Collapsed;
        UpdateActions();
    }

    private async void Register_Click(object sender, RoutedEventArgs e) => await RegisterAsync();

    private async Task RegisterAsync()
    {
        if (busy || selected is null || PartInput.SelectedItem is not PartOfSpeech part || !CanRegister())
        {
            return;
        }

        var dictionary = selected;
        var before = editingWord;
        var word = new DictionaryWord(ReadingInput.Text, SurfaceInput.Text, part.Code, CommentInput.Text, before?.Variant ?? "");
        if (new[] { word.Reading, word.Surface, word.Comment }.Any(text => text.Any(char.IsControl)))
        {
            ShowStatusDetails(state.Messages.Prepend("入力に制御文字が含まれています。"));
            return;
        }

        word = DictionaryWordFormat.ForWrite(dictionary.Id.Ime, word);
        if (word == before)
        {
            ResetWordEntry();
            ReadingInput.Focus();
            return;
        }
        if (dictionary.Words.Any(existing => existing != before && WordKey.Of(existing) == WordKey.Of(word)))
        {
            var duplicate = dictionary.Words.First(existing => existing != before && WordKey.Of(existing) == WordKey.Of(word));
            SetStatus("同じよみ・単語・品詞が登録済みです");
            OfferReveal(dictionary.Id, duplicate, "登録済みの単語を表示");
            return;
        }

        bool registered = false;
        await RunActionAsync(before is null ? "単語を登録しています…" : "単語を更新しています…", async () =>
        {
            var next = await service.EditAsync(dictionary.Id, new WordChange(before, word), dictionary.Identity);
            await RenderStateAsync(next);
            if (next.Dictionaries.FirstOrDefault(item => item.Id == dictionary.Id && item.Identity == dictionary.Identity)
                    ?.Words.Contains(word) != true)
            {
                throw new InvalidOperationException("保存を確認できませんでした。入力内容は保持しました。");
            }

            ResetWordEntry();
            RememberWordEdit(dictionary, [new(before, word)]);
            OfferReveal(dictionary.Id, word);
            registered = true;
            await RememberRegistrationAsync(dictionary.Id);
            return before is null ? "単語を登録しました" : "単語を更新しました";
        });
        if (registered && !closed)
        {
            ReadingInput.Focus();
        }
    }

    private void Registration_CompositionStarted(object sender, TextCompositionEventArgs e)
    {
        var field = e.OriginalSource as TextBox ?? Keyboard.FocusedElement as TextBox;
        if (field == ReadingInput || field == SurfaceInput || field == CommentInput)
        {
            composingField = field;
        }
    }

    private void Registration_CompositionCompleted(object sender, TextCompositionEventArgs e) => composingField = null;

    private void Registration_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus == composingField)
        {
            composingField = null;
        }
    }

    private async void Registration_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (busy || e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || composingField is not null)
        {
            return;
        }

        if (PartInput.IsDropDownOpen && (PartInput.IsKeyboardFocusWithin || sender is ComboBoxItem))
        {
            // The ComboBox commits its highlighted choice before advancing the focus.
            if (!pendingPartAdvance && !e.IsRepeat)
            {
                pendingPartAdvance = true;
                await Dispatcher.Yield(DispatcherPriority.Input);
                pendingPartAdvance = false;
                if (!closed && !busy && !PartInput.IsDropDownOpen)
                {
                    CommentInput.Focus();
                }
            }
            return;
        }

        System.Windows.Controls.Control? next = ReadingInput.IsKeyboardFocusWithin || e.OriginalSource == ReadingInput ? SurfaceInput :
            SurfaceInput.IsKeyboardFocusWithin || e.OriginalSource == SurfaceInput ? PartInput :
            PartInput.IsKeyboardFocusWithin || e.OriginalSource == PartInput ? CommentInput : null;
        bool submit = CommentInput.IsKeyboardFocusWithin || e.OriginalSource == CommentInput;
        if (next is null && !submit)
        {
            return;
        }

        e.Handled = true;
        if (e.IsRepeat)
        {
            return;
        }
        if (next is not null)
        {
            next.Focus();
            return;
        }

        if (!CanRegister())
        {
            if (string.IsNullOrWhiteSpace(ReadingInput.Text))
            {
                ReadingInput.Focus();
            }
            else if (string.IsNullOrWhiteSpace(SurfaceInput.Text))
            {
                SurfaceInput.Focus();
            }
            else
            {
                PartInput.Focus();
            }
            return;
        }

        await RegisterAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } dictionary || SelectedWords() is not { Length: > 0 } words) return;
        var peers = LinkedDictionaries(dictionary.Id).Select(item => item.Name).ToArray();
        string summary = words.Length == 1 ? $"「{dictionary.Name}」から「{words[0].Surface}」を削除します。"
            : $"「{dictionary.Name}」から選択した {words.Length:N0} 語を削除します。";
        if (peers.Length > 0)
        {
            summary += $"\n同期で変更が伝わる辞書　{string.Join("、", peers)}";
        }
        if (state.CloudSharedDictionaries.Contains(dictionary.Id) ||
            LinkedDictionaries(dictionary.Id).Any(peer => state.CloudSharedDictionaries.Contains(peer.Id)))
        {
            summary += "\nPC間で同期中の辞書にも反映されます。";
        }

        await RunActionAsync("削除を確認しています…", async () =>
        {
            if (!await ShowConfirmationAsync("単語を削除", summary, "削除する"))
            {
                return null;
            }

            var changes = words.Select(word => new WordChange(word, null)).ToArray();
            await RenderStateAsync(await service.EditWordsAsync(dictionary.Id, dictionary.Identity, changes));
            RememberWordEdit(dictionary, changes);
            if (editingWord is { } editing && words.Contains(editing))
            {
                ResetWordEntry();
            }
            return $"「{dictionary.Name}」からの削除を処理しました";
        });
    }

    private Task RunStateActionAsync(string pending, string success, Func<Task<LocalDictionaryState>> action, bool background = false) =>
        RunActionAsync(pending, async () =>
        {
            await RenderStateAsync(await action());
            return success;
        }, background);

    private async Task RunActionAsync(string pending, Func<Task<string?>> action, bool background = false)
    {
        if (busy || closed)
        {
            return;
        }

        var previousStatus = actionStatus;
        var previousFocus = Keyboard.FocusedElement;
        busy = true;
        InteractionPanel.IsEnabled = background;
        UpdateActions();
        SetStatus(pending);
        try
        {
            var result = await action();
            if (!closed)
            {
                SetStatus(result is null ? previousStatus : $"{result}　{DateTime.Now:HH:mm:ss}");
            }
        }
        catch (Exception error)
        {
            if (!closed)
            {
                SetStatus("処理を完了できませんでした");
                ShowStatusDetails(state.Messages.Prepend(error.Message));
            }
        }
        finally
        {
            busy = false;
            if (!closed)
            {
                InteractionPanel.IsEnabled = true;
                UpdateActions();
                if (!background && previousFocus is UIElement { IsEnabled: true, IsVisible: true } element)
                {
                    element.Focus();
                }
            }
        }
    }

    private async Task RenderStateAsync(LocalDictionaryState next)
    {
        var messages = next.Messages.ToList();
        bool newPartTable = false;
        foreach (var ime in next.Dictionaries.Select(item => item.Id.Ime).Distinct())
        {
            if (parts.ContainsKey(ime))
            {
                continue;
            }
            try
            {
                parts[ime] = await service.GetPartsOfSpeechAsync(ime);
                newPartTable = true;
            }
            catch (Exception error)
            {
                messages.Add($"{ImeName(ime)}の品詞を読み込めませんでした。{error.Message}");
            }
        }

        if (closed)
        {
            return;
        }

        bool dictionariesChanged = state.Dictionaries.Count != next.Dictionaries.Count ||
                                   state.Dictionaries.Zip(next.Dictionaries).Any(pair =>
                                       pair.First.Id != pair.Second.Id || pair.First.Name != pair.Second.Name ||
                                       pair.First.Identity != pair.Second.Identity ||
                                       pair.First.ExcludedEntryCount != pair.Second.ExcludedEntryCount ||
                                       !pair.First.Words.SequenceEqual(pair.Second.Words));
        if (DictionaryList.ItemsSource is not null && !newPartTable && !dictionariesChanged &&
            state.Links.SequenceEqual(next.Links) &&
            state.LocalSharedDictionaries.SetEquals(next.LocalSharedDictionaries) &&
            state.CloudSharedDictionaries.SetEquals(next.CloudSharedDictionaries) &&
            state.LocalProgress.Select(item => (item.Key, item.Value with { CheckedAt = null }))
                .SequenceEqual(next.LocalProgress.Select(item => (item.Key, item.Value with { CheckedAt = null }))) &&
            state.CloudProgress.Select(item => (item.Key, item.Value with { CheckedAt = null }))
                .SequenceEqual(next.CloudProgress.Select(item => (item.Key, item.Value with { CheckedAt = null }))))
        {
            state = next;
            UpdateDictionaryEmptyState();
            UpdateActions();
            ShowStatusDetails(messages);
            return;
        }

        SaveDictionaryDraft();
        state = next;
        RenderImeDictionaries();
        ShowStatusDetails(messages);
    }

    private ImeKind ShownIme => ImeTabs.SelectedItem == GoogleTab ? ImeKind.Google : ImeKind.Microsoft;

    private void ImeTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || e.OriginalSource != ImeTabs)
        {
            return;
        }

        SaveDictionaryDraft();
        RenderImeDictionaries();
        RenderStatus();
    }

    private void RenderImeDictionaries()
    {
        ImeKind ime = ShownIme;
        var previous = selectedByIme.GetValueOrDefault(ime);
        var rows = state.Dictionaries
            .Where(dictionary => dictionary.Id.Ime == ime)
            .OrderBy(dictionary => dictionary.Name, StringComparer.CurrentCulture)
            .Select(dictionary => new DictionaryRow(dictionary, ImeName(ime),
                state.LocalProgress.GetValueOrDefault(dictionary.Id),
                state.CloudProgress.GetValueOrDefault(dictionary.Id)))
            .ToArray();
        rendering = true;
        try
        {
            DictionaryList.ItemsSource = rows;
            var item = rows.FirstOrDefault(row => row.Dictionary.Id == previous) ?? rows.FirstOrDefault();
            DictionaryList.SelectedItem = item;
            OpenGoogleTool.Visibility = ime == ImeKind.Google ? Visibility.Visible : Visibility.Collapsed;
            OpenMicrosoftTool.Visibility = ime == ImeKind.Microsoft ? Visibility.Visible : Visibility.Collapsed;
            ShowDictionary(item?.Dictionary);
        }
        finally
        {
            rendering = false;
        }
        UpdateActions();
    }

    private void DictionaryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || e.OriginalSource != DictionaryList)
        {
            return;
        }
        SaveDictionaryDraft();
        rendering = true;
        try
        {
            ShowDictionary((DictionaryList.SelectedItem as DictionaryRow)?.Dictionary);
            RevealWordButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            rendering = false;
        }
        UpdateActions();
    }

    private void SaveDictionaryDraft()
    {
        if (selected is not { } dictionary)
        {
            return;
        }

        drafts[dictionary.Id] = new DictionaryDraft(dictionary.Identity, SearchInput.Text, ReadingInput.Text,
            SurfaceInput.Text, CommentInput.Text, (PartInput.SelectedItem as PartOfSpeech)?.Code, editingWord,
            SelectedWords());
    }

    private void ShowDictionary(ImeDictionary? dictionary)
    {
        selected = dictionary;
        if (revealWord?.Id != dictionary?.Id) RevealWordButton.Visibility = Visibility.Collapsed;
        UpdateDictionaryEmptyState();
        DictionaryDraft? draft = null;
        if (dictionary is not null)
        {
            selectedByIme[dictionary.Id.Ime] = dictionary.Id;
            if (drafts.TryGetValue(dictionary.Id, out var remembered) &&
                string.Equals(remembered.Identity, dictionary.Identity, StringComparison.Ordinal))
            {
                draft = remembered;
            }
        }

        bool google = dictionary?.Id.Ime == ImeKind.Google;
        SearchInput.Text = draft?.Search ?? string.Empty;
        ReadingInput.Text = draft?.Reading ?? string.Empty;
        SurfaceInput.Text = draft?.Surface ?? string.Empty;
        CommentInput.Text = draft?.Comment ?? string.Empty;
        editingWord = draft?.Editing;
        RegisterButton.Content = editingWord is null ? "登録" : "変更を保存";
        CancelEditButton.Visibility = editingWord is null ? Visibility.Collapsed : Visibility.Visible;
        IReadOnlyList<PartOfSpeech> options = selected is not null && parts.TryGetValue(selected.Id.Ime, out var table)
            ? table : [];
        PartInput.ItemsSource = options;
        uint defaultPart = google ? 1u : 100u;
        PartInput.SelectedItem = options.FirstOrDefault(option => option.Code == draft?.Part) ??
                                 options.FirstOrDefault(option => option.Code == defaultPart) ??
                                 options.FirstOrDefault();
        RenderWords(draft?.Words);
    }

    private void UpdateDictionaryEmptyState()
    {
        EmptyDictionaries.Visibility = selected is null ? Visibility.Visible : Visibility.Collapsed;
        string ime = ImeName(ShownIme);
        EmptyDictionaries.Text = state.Messages.Any(message => message.StartsWith($"{ime}　", StringComparison.Ordinal))
            ? "辞書を読み込めません" : "辞書は0件です";
    }

    private void RenderWords(IReadOnlyList<DictionaryWord>? previous = null)
    {
        var query = DictionarySearch.Normalize(SearchInput.Text.Trim());
        var words = (selected?.Words ?? [])
            .Select(word => new WordRow(word, PartName(word.PartOfSpeech)))
            .Where(row => DictionarySearch.Matches(row.Word, row.Part, query))
            .ToArray();
        WordList.ItemsSource = words;
        if (previous is { Count: > 0 })
        {
            var selectedWords = previous.ToHashSet();
            foreach (var row in words.Where(row => selectedWords.Contains(row.Word)))
                WordList.SelectedItems.Add(row);
        }
        EmptyWords.Text = selected is null ? "辞書を選択してください" :
            query.Length > 0 ? "該当する単語がありません" : "登録単語がありません";
        EmptyWords.Visibility = words.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string PartName(uint code) =>
        selected is { } current && parts.TryGetValue(current.Id.Ime, out var table)
            ? table.FirstOrDefault(option => option.Code == code)?.Name ?? $"品詞 {code}"
            : $"品詞 {code}";

    private static string ImeName(ImeKind ime) => ime == ImeKind.Google ? "Google日本語入力" : "Microsoft IME";

    private IEnumerable<ImeDictionary> LinkedDictionaries(DictionaryId id)
    {
        var peers = state.Links
            .Where(link => link.Google == id || link.Microsoft == id)
            .Select(link => link.Google == id ? link.Microsoft : link.Google)
            .ToHashSet();
        return state.Dictionaries.Where(item => peers.Contains(item.Id));
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!rendering)
        {
            RenderWords(SelectedWords());
            UpdateActions();
        }
    }

    private void WordList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();
    private void AddInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateActions();
    private void PartInput_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private bool CanRegister() => selected is { ExcludedEntryCount: 0 } && PartInput.SelectedItem is PartOfSpeech &&
                                  !string.IsNullOrWhiteSpace(ReadingInput.Text) && !string.IsNullOrWhiteSpace(SurfaceInput.Text);

    private void UpdateActions()
    {
        if (rendering || closed)
        {
            return;
        }

        bool canEdit = selected is { ExcludedEntryCount: 0 };
        RegisterButton.IsEnabled = !busy && CanRegister();
        CopyWordsButton.IsEnabled = !busy && canEdit;
        DeleteButton.IsEnabled = !busy && canEdit && WordList.SelectedItems.Count > 0;
        EditButton.IsEnabled = !busy && canEdit && WordList.SelectedItems.Count == 1 && WordList.SelectedItem is WordRow row &&
                               PartInput.Items.OfType<PartOfSpeech>().Any(part => part.Code == row.Word.PartOfSpeech);
        CloudButton.IsEnabled = !busy;
        DictionaryActionsButton.IsEnabled = !busy;
        ReloadButton.IsEnabled = !busy;
        SyncButton.IsEnabled = !busy;
        OpenGoogleTool.IsEnabled = !busy;
        OpenMicrosoftTool.IsEnabled = !busy;
        AddDictionaryButton.IsEnabled = !busy;
        SharingSettingsButton.IsEnabled = !busy && selected is not null;
        var id = selected?.Id;
        var peers = id is null ? [] : CurrentPeerIds(state, id);
        bool synced = peers.Length == 1 && state.LocalSharedDictionaries.Contains(id!) &&
                      state.Dictionaries.Any(item => item.Id == peers[0] && item.Name == selected!.Name);
        string peer = PeerButtonName(ShownIme);
        SyncSameNameButton.IsEnabled = !busy && canEdit && peers.Length <= 1 && !synced;
        SyncSameNameButton.Content = synced ? $"{peer}と同期中" : $"{peer}と同期";
        SyncSameNameButton.ToolTip = peers.Length > 1 ? "同期設定で変更する同期先を選んでください。"
            : $"選択した辞書と同名の{peer}辞書を同期します。";
        DeleteDictionaryDirectButton.IsEnabled = !busy && canEdit && id != DefaultMicrosoftDictionary;
        DeleteDictionaryDirectButton.ToolTip = id == DefaultMicrosoftDictionary ? "Microsoft IMEの既定辞書は保護されています。" : null;
        var microsoft = id?.Ime == ImeKind.Microsoft ? id : state.Links.FirstOrDefault(link => link.Google == id)?.Microsoft;
        int pending = id is null ? 0 :
            state.LocalConflicts.Count(item => item.Link.Microsoft == id || item.Link.Google == id) +
            state.UnassignedWords.Count(item => item.Microsoft == microsoft);
        SharingSettingsButton.Content = pending > 0 ? $"PC内同期の設定 ({pending})" : "PC内同期の設定";
        SyncSameNameButton.Visibility = synced ? Visibility.Collapsed : Visibility.Visible;
        SearchInput.IsEnabled = selected is not null;
        ReadingInput.IsEnabled = canEdit;
        SurfaceInput.IsEnabled = canEdit;
        PartInput.IsEnabled = canEdit && PartInput.HasItems;
        CommentInput.IsEnabled = canEdit;
    }

    private void SetStatus(string text)
    {
        actionStatus = text;
        RenderStatus();
    }

    private void ShowStatusDetails(IEnumerable<string> messages)
    {
        statusIssues = messages.Where(message => !string.IsNullOrWhiteSpace(message)).Distinct().ToArray();
        StatusMessageList.ItemsSource = statusIssues;
        RenderStatus();
    }

    private void RenderStatus()
    {
        bool hasIssues = statusIssues.Length > 0;
        bool canDiagnoseGoogle = ShownIme == ImeKind.Google ||
            statusIssues.Any(issue => issue.StartsWith("Google日本語入力　", StringComparison.Ordinal));
        bool canDiagnoseMicrosoft = ShownIme == ImeKind.Microsoft ||
            statusIssues.Any(issue => issue.StartsWith("Microsoft IME　", StringComparison.Ordinal));
        CopyGoogleDiagnosticsButton.Visibility = canDiagnoseGoogle ? Visibility.Visible : Visibility.Collapsed;
        CopyMicrosoftDiagnosticsButton.Visibility = canDiagnoseMicrosoft ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = hasIssues ? $"{actionStatus}  ｜  要確認 {statusIssues.Length:N0}件" : actionStatus;
        StatusDetailsButton.Content = hasIssues ? $"要確認 ({statusIssues.Length:N0})" : "詳細";
        StatusText.SetResourceReference(ForegroundProperty, hasIssues ? "Issue" : "Muted");
        PublishTrayStatus();
    }

    private void StatusDetails_Click(object sender, RoutedEventArgs e)
    {
        if (!StatusDetails.IsOpen)
        {
            DiagnosticsStatus.Text = "";
            RenderSyncDetails();
            _ = LoadGoogleVersionAsync();
        }
        StatusDetails.IsOpen = !StatusDetails.IsOpen;
    }

    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        CopyGoogleDiagnosticsButton.IsEnabled = false;
        CopyMicrosoftDiagnosticsButton.IsEnabled = false;
        DiagnosticsStatus.Text = "診断中…";
        try
        {
            object report = sender == CopyMicrosoftDiagnosticsButton
                ? await service.GetMicrosoftDiagnosticsAsync()
                : await Task.Run(() => GoogleDictionaryProvider.Diagnose());
            if (closed) return;
            Clipboard.SetText(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
            DiagnosticsStatus.Text = "コピーしました";
        }
        catch (ExternalException)
        {
            DiagnosticsStatus.Text = "コピーできませんでした。再試行してください。";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            DiagnosticsStatus.Text = $"診断を取得できませんでした。{error.Message}";
        }
        finally
        {
            CopyGoogleDiagnosticsButton.IsEnabled = true;
            CopyMicrosoftDiagnosticsButton.IsEnabled = true;
        }
    }

    private Task<bool> ShowConfirmationAsync(string title, string message, string buttonText, string? companion = null, bool companionChecked = false)
    {
        if (closed)
        {
            return Task.FromResult(false);
        }
        confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmTitle.Text = title;
        ConfirmMessage.Text = message;
        ConfirmAction.Content = buttonText;
        ConfirmCompanionText.Text = companion ?? "";
        ConfirmCompanion.IsChecked = companionChecked;
        ConfirmCompanion.Visibility = companion is null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmOverlay.Visibility = Visibility.Visible;
        CancelAction.Focus();
        return confirmation.Task;
    }

    private void FinishConfirmation(bool accepted)
    {
        var pending = confirmation;
        confirmation = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        pending?.TrySetResult(accepted);
    }

    private void ConfirmAction_Click(object sender, RoutedEventArgs e) => FinishConfirmation(true);
    private void CancelAction_Click(object sender, RoutedEventArgs e) => FinishConfirmation(false);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && confirmation is not null)
        {
            FinishConfirmation(false);
            e.Handled = true;
        }
    }

    private sealed record DictionaryDraft(string Identity, string Search, string Reading, string Surface, string Comment,
        uint? Part, DictionaryWord? Editing, IReadOnlyList<DictionaryWord> Words)
    {
        internal bool HasChanges => Editing is null ? Reading.Length + Surface.Length + Comment.Length > 0 :
            Reading != Editing.Reading || Surface != Editing.Surface || Comment != Editing.Comment || Part != Editing.PartOfSpeech;
    }

    private sealed record DictionaryRow(ImeDictionary Dictionary, string Ime, DictionarySyncProgress? Local, DictionarySyncProgress? Cloud)
    {
        public string Name => Dictionary.Name;
        public string AutomationName => $"{Ime} {Name}";
        public string WordCount => $"{Dictionary.Words.Count:N0}件";
        public bool IsShared => Local is not null || Cloud is not null;
        public string ShareLabel => string.Join(" / ", new[] { Local is null ? null : ShortStatus("PC内", Local),
            Cloud is null ? null : ShortStatus("PC間", Cloud) }.OfType<string>());
        private static string ShortStatus(string scope, DictionarySyncProgress progress) => progress.Status switch
        {
            "差分なし" or "同期先を確認" => scope + " 確認済み",
            _ => scope + " " + progress.Status
        };
        public string ShareStatus => IsShared ? ShareLabel : "同期なし";

    }

    private sealed record WordRow(DictionaryWord Word, string Part)
    {
        public string Reading => Word.Reading;
        public string Surface => Word.Surface;
        public string Comment => Word.Comment;
        public string AutomationName => $"{Word.Reading} {Word.Surface} {Part}";
    }
}
