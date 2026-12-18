using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImeSync;

internal partial class CloudWindow : Window
{
    private readonly LocalDictionaryService service;
    private CloudSettingsView state = new(null, [], [], [], [], []);
    private TaskCompletionSource<bool>? confirmation;
    private bool rendering = true;
    private bool busy;
    private bool closed;

    public CloudWindow(LocalDictionaryService service, int initialTab = 0)
    {
        this.service = service;
        InitializeComponent();
        Title = AppInfo.WindowTitle("PC間同期");
        SettingsTabs.SelectedIndex = initialTab;
        ProviderPicker.ItemsSource = new[]
        {
            new ProviderRow(CloudBackend.GitHub, "GitHub"),
            new ProviderRow(CloudBackend.OneDrive, "OneDrive"),
            new ProviderRow(CloudBackend.GoogleDrive, "Google Drive")
        };
        ProviderPicker.SelectedIndex = 0;
        GitHubNewRepositoryName.Text = GitHubRepositoryCatalog.DefaultRepositoryName;
        rendering = false;
        UpdateProviderFields();
        UpdateActions();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        await RunAsync("設定を読み込んでいます…", async () =>
        {
            RenderState(await service.GetCloudStateAsync(), useActiveConnection: true);
            return "接続設定を読み込みました";
        });
        if (!closed && githubSetup.IsConfigured)
        {
            await RunAsync("GitHub認証を確認しています…", async () =>
            {
                githubAccount = githubSetup.LastSignIn();
                if (githubAccount is { } account && IsGitHubProvider)
                {
                    await ReloadGitHubRepositoriesAsync(account, githubLifetime.Token);
                }
                return null;
            });
        }
    }

    internal async Task RefreshAfterAutomaticSyncAsync()
    {
        if (busy || closed) return;
        var latest = await service.GetCloudStateAsync();
        if (!busy && !closed) RenderState(latest);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        closed = true;
        githubLifetime.Cancel();
        githubLifetime.Dispose();
        TokenInput.Clear();
        ClearPassphrases();
        confirmation?.TrySetResult(false);
    }

    private async void SaveConnection_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderPicker.SelectedItem is not ProviderRow provider)
        {
            return;
        }

        string location = LocationInput.Text.Trim();
        string branch = provider.Backend == CloudBackend.GitHub ? BranchInput.Text.Trim() : "";
        string? token = provider.Backend == CloudBackend.GitHub ? TokenInput.Password : null;
        TokenInput.Clear();
        await RunAsync("接続先を確認しています…", async () =>
        {
            RenderState(await service.SaveCloudConnectionAsync(provider.Backend, location, branch, token),
                useActiveConnection: true);
            return "接続先を保存しました";
        }, token);
    }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectionPicker.SelectedItem is not ConnectionRow { Connection: { } connection })
        {
            return;
        }

        await RunAsync("接続先を切り替えています…", async () =>
        {
            RenderState(await service.ActivateCloudConnectionAsync(connection.Id), useActiveConnection: true);
            return "接続先を切り替えました";
        });
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("PC間同期を停止しています…", async () =>
        {
            RenderState(await service.ActivateCloudConnectionAsync(null), useActiveConnection: true);
            return "PC間同期を停止しました";
        });

    private async void Sync_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("選択した辞書を同期しています…", async () =>
        {
            var result = await service.SyncAsync();
            var latest = await service.GetCloudStateAsync();
            RenderState(latest with { Messages = latest.Messages.Concat(result.Messages).Distinct().ToArray() });
            return "同期結果を読み込みました";
        });

    private async void SaveBinding_Click(object sender, RoutedEventArgs e)
    {
        if (state.Active is not { } connection || DictionaryList.SelectedItem is not DictionaryRow { Dictionary: { } dictionary } row)
        {
            return;
        }

        string name = BindingName.Text.Trim();
        bool includeExisting = IncludeExisting.IsChecked == true;
        await RunAsync("同期する辞書を確認しています…", async () =>
        {
            string summary = $"「{row.Name}」を、{BackendName(connection.Backend)}の同期名「{name}」に接続します。";
            summary += includeExisting
                ? $"\nこのPCの既存の単語 {dictionary.Words.Count:N0} 件を同期対象に含めます。"
                : "\nこのPCからは同期開始後に変更した単語を送信します。";
            if (!await ConfirmAsync("辞書を同期対象にする", summary, "同期対象にする"))
            {
                return null;
            }

            RenderState(await service.SetCloudBindingAsync(dictionary.Id, name, includeExisting));
            return $"「{name}」を同期対象に設定しました";
        });
    }

    private async void RemoveBinding_Click(object sender, RoutedEventArgs e)
    {
        if (DictionaryList.SelectedItem is not DictionaryRow { Binding: { } binding } row)
        {
            return;
        }

        await RunAsync("同期対象の解除を確認しています…", async () =>
        {
            if (!await ConfirmAsync("同期対象から外す", $"「{row.Name}」のPC間同期を解除します。", "対象から外す"))
            {
                return null;
            }

            RenderState(await service.SetCloudBindingAsync(binding.Dictionary, null, false));
            return "辞書を同期対象から外しました";
        });
    }

    private async void Resolve_Click(object sender, RoutedEventArgs e)
    {
        if (ConflictList.SelectedItem is not ConflictRow row || ChoiceList.SelectedItem is not ChoiceRow choice)
        {
            return;
        }

        await RunAsync("採用する案を確認しています…", async () =>
        {
            string action = choice.Choice.Word is null ? "削除を適用" : "この版を適用";
            if (!await ConfirmAsync("競合を解消する", $"同期名「{row.Conflict.Channel}」に次の案を適用します。\n\n{choice.Display}", action))
            {
                return null;
            }

            RenderState(await service.ResolveCloudConflictAsync(row.Conflict.Channel, row.Conflict.WordId, choice.Choice.Operation));
            return "選んだ案を保存しました";
        });
    }

    private async void JoinCloudDictionary_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("同期辞書を確認しています…", async () =>
        {
            var dialog = new CloudJoinWindow(service) { Owner = this };
            dialog.ShowDialog();
            if (dialog.Joined)
            {
                RenderState(await service.GetCloudStateAsync());
            }
            return null;
        });

    private async Task RunAsync(string pending, Func<Task<string?>> operation, string? secret = null)
    {
        if (busy || closed)
        {
            return;
        }

        string priorStatus = StatusText.Text;
        busy = true;
        UpdateActions();
        StatusText.Text = pending;
        try
        {
            string? result = await operation();
            if (!closed)
            {
                StatusText.Text = result ?? priorStatus;
            }
        }
        catch (Exception error)
        {
            if (!closed)
            {
                string detail = string.IsNullOrEmpty(secret) ? error.Message : error.Message.Replace(secret, "••••", StringComparison.Ordinal);
                StatusText.Text = "処理を完了できませんでした";
                ShowMessages(state.Messages.Append(detail));
            }
        }
        finally
        {
            busy = false;
            UpdateActions();
        }
    }

    private void RenderState(CloudSettingsView next, bool useActiveConnection = false)
    {
        if (closed)
        {
            return;
        }

        bool changedConnection = state.Active?.Id != next.Active?.Id;
        var priorConnection = (ConnectionPicker.SelectedItem as ConnectionRow)?.Connection?.Id;
        var priorDictionary = DictionaryList.SelectedItem as DictionaryRow;
        var priorConflict = (ConflictList.SelectedItem as ConflictRow)?.Conflict;
        var priorChoice = (ChoiceList.SelectedItem as ChoiceRow)?.Choice.Operation;
        state = next;
        rendering = true;
        try
        {
            ActiveConnectionText.Text = next.Active is { } active ? ConnectionLabel(active) : "未接続";
            var connections = new[] { new ConnectionRow(null, "新しい接続先") }
                .Concat(next.Connections.Select(item => new ConnectionRow(item, ConnectionLabel(item)))).ToArray();
            ConnectionPicker.ItemsSource = connections;
            ConnectionPicker.SelectedItem = connections.FirstOrDefault(item =>
                item.Connection?.Id == (useActiveConnection ? next.Active?.Id : priorConnection)) ?? connections[0];
            if (useActiveConnection || changedConnection)
            {
                ReadConnectionFields();
            }

            var dictionaryRows = next.Dictionaries.Select(dictionary => new DictionaryRow(
                    dictionary.Id, $"{ImeName(dictionary.Id.Ime)}　{dictionary.Name}", dictionary,
                    next.Bindings.FirstOrDefault(binding => binding.Dictionary == dictionary.Id)))
                .Concat(next.Bindings.Where(binding => next.Dictionaries.All(dictionary => dictionary.Id != binding.Dictionary))
                    .Select(binding => new DictionaryRow(binding.Dictionary,
                        $"{ImeName(binding.Dictionary.Ime)}　辞書の読込待ち", null, binding)))
                .ToArray();
            DictionaryList.ItemsSource = dictionaryRows;
            DictionaryList.SelectedItem = dictionaryRows.FirstOrDefault(row => row.Id == priorDictionary?.Id) ?? dictionaryRows.FirstOrDefault();
            EmptyDictionaries.Visibility = dictionaryRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (DictionaryList.SelectedItem is not DictionaryRow current || current.Id != priorDictionary?.Id ||
                current.Binding != priorDictionary?.Binding || changedConnection)
            {
                ReadBindingFields();
            }

            var conflicts = next.Conflicts.Select(item => new ConflictRow(item)).ToArray();
            ConflictList.ItemsSource = conflicts;
            ConflictList.SelectedItem = conflicts.FirstOrDefault(row => priorConflict is not null &&
                row.Conflict.Channel == priorConflict.Channel && row.Conflict.WordId == priorConflict.WordId) ?? conflicts.FirstOrDefault();
            ConflictTab.Header = conflicts.Length == 0 ? "競合" : $"競合（{conflicts.Length:N0}）";
            EmptyConflicts.Visibility = conflicts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderChoices(priorChoice);
        }
        finally
        {
            rendering = false;
        }

        ShowMessages(next.Messages);
        UpdateProviderFields();
        UpdateActions();
        RenderEncryption();
    }

    private void ShowMessages(IEnumerable<string> messages)
    {
        var items = messages.Distinct().ToArray();
        MessagesList.ItemsSource = items;
        MessagePanel.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Connection_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rendering || e.OriginalSource != ConnectionPicker)
        {
            return;
        }
        ReadConnectionFields();
        UpdateProviderFields();
        UpdateActions();
    }

    private void ReadConnectionFields()
    {
        var connection = (ConnectionPicker.SelectedItem as ConnectionRow)?.Connection;
        ProviderPicker.SelectedItem = ProviderPicker.Items.OfType<ProviderRow>()
            .FirstOrDefault(item => item.Backend == (connection?.Backend ?? CloudBackend.GitHub));
        LocationInput.Text = connection?.Location ?? "";
        BranchInput.Text = connection is { Backend: CloudBackend.GitHub } ? connection.Branch : "main";
        TokenInput.Clear();
    }

    private async void Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering)
        {
            UpdateProviderFields();
            UpdateActions();
            if (!closed && IsGitHubProvider && githubAccount is { } account && !githubRepositoriesLoaded)
            {
                await RefreshGitHubRepositoriesAsync(account);
            }
        }
    }

    private void UpdateProviderFields()
    {
        var backend = (ProviderPicker.SelectedItem as ProviderRow)?.Backend ?? CloudBackend.GitHub;
        bool github = backend == CloudBackend.GitHub;
        GitHubSetupPanel.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        ManualGitHubConnection.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        UpdateManualConnectionVisibility();
        Grid.SetColumnSpan(LocationFields, github ? 1 : 2);
        BranchFields.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        TokenFields.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        LocationLabel.Content = github ? "非公開リポジトリ（所有者/名前）" : "PCに同期済みのフォルダーのパス";
        ConnectionHint.Text = github
            ? "選択した非公開リポジトリに対して、Contentsの読み取りと書き込みを許可したfine-grainedトークンを使用します。登録済みの接続先では空欄のまま現在のトークンを使えます。"
            : $"{BackendName(backend)}のデスクトップアプリが同期しているフォルダーを指定してください。";
    }

    private void Dictionary_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering && e.OriginalSource == DictionaryList)
        {
            ReadBindingFields();
            UpdateActions();
        }
    }

    private void ReadBindingFields()
    {
        BindingName.Text = (DictionaryList.SelectedItem as DictionaryRow)?.Binding?.Name ?? "";
        IncludeExisting.IsChecked = true;
    }

    private void Conflict_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!rendering && e.OriginalSource == ConflictList)
        {
            RenderChoices();
            UpdateActions();
        }
    }

    private void RenderChoices(Guid? preferred = null)
    {
        var choices = (ConflictList.SelectedItem as ConflictRow)?.Conflict.Choices
            .Select(item => new ChoiceRow(item)).ToArray() ?? [];
        ChoiceList.ItemsSource = choices;
        ChoiceList.SelectedItem = choices.FirstOrDefault(item => item.Choice.Operation == preferred);
    }

    private void Choice_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void Input_Changed(object sender, TextChangedEventArgs e) => UpdateActions();

    private void UpdateActions()
    {
        if (rendering || closed)
        {
            return;
        }

        bool active = state.Active is not null;
        var row = DictionaryList.SelectedItem as DictionaryRow;
        var provider = ProviderPicker.SelectedItem as ProviderRow;
        var choice = ConnectionPicker.SelectedItem as ConnectionRow;
        SettingsTabs.IsEnabled = !busy;
        SyncButton.IsEnabled = !busy && active;
        StopButton.IsEnabled = active;
        ActivateButton.IsEnabled = choice?.Connection is { } connection && connection.Id != state.Active?.Id;
        SaveConnectionButton.IsEnabled = provider is not null && !string.IsNullOrWhiteSpace(LocationInput.Text) &&
            (provider.Backend != CloudBackend.GitHub || !string.IsNullOrWhiteSpace(BranchInput.Text));
        RemoveBindingButton.IsEnabled = active && row?.Binding is not null;
        BindingName.IsEnabled = active && row?.Dictionary is not null;
        IncludeExisting.IsEnabled = BindingName.IsEnabled;
        SaveBindingButton.IsEnabled = BindingName.IsEnabled && !string.IsNullOrWhiteSpace(BindingName.Text) &&
            row?.Binding?.Name != BindingName.Text.Trim();
        SaveBindingButton.Content = row?.Binding is null ? "同期対象にする" : "同期名を変更";
        ResolveButton.IsEnabled = active && ChoiceList.SelectedItem is ChoiceRow;
        JoinCloudDictionaryButton.IsEnabled = active && state.Active is not null;
        UpdateGitHubActions();
        UpdateEncryptionActions();
    }

    private Task<bool> ConfirmAsync(string title, string summary, string accept)
    {
        if (closed)
        {
            return Task.FromResult(false);
        }

        confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfirmTitle.Text = title;
        ConfirmSummary.Text = summary;
        AcceptConfirm.Content = accept;
        ConfirmOverlay.Visibility = Visibility.Visible;
        CancelConfirm.Focus();
        return confirmation.Task;
    }

    private void FinishConfirmation(bool accepted)
    {
        var pending = confirmation;
        confirmation = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        pending?.TrySetResult(accepted);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void CancelConfirm_Click(object sender, RoutedEventArgs e) => FinishConfirmation(false);
    private void AcceptConfirm_Click(object sender, RoutedEventArgs e) => FinishConfirmation(true);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }
        if (GitHubAuthOverlay.IsVisible)
        {
            githubLoginCancellation?.Cancel();
            e.Handled = true;
        }
        else if (confirmation is not null)
        {
            FinishConfirmation(false);
            e.Handled = true;
        }
    }

    private static string ImeName(ImeKind ime) => ime == ImeKind.Google ? "Google日本語入力" : "Microsoft IME";

    private static string BackendName(CloudBackend backend) => backend switch
    {
        CloudBackend.GitHub => "GitHub",
        CloudBackend.OneDrive => "OneDrive",
        CloudBackend.GoogleDrive => "Google Drive",
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    private static string ConnectionLabel(CloudConnection connection) => connection.Backend == CloudBackend.GitHub
        ? $"GitHub　{connection.Location}（{connection.Branch}）"
        : $"{BackendName(connection.Backend)}　{connection.Location}";

    private static string DescribePart(string part)
    {
        if (part.StartsWith("g:", StringComparison.Ordinal) &&
            uint.TryParse(part.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint code))
        {
            return GoogleDictionaryProvider.Positions.FirstOrDefault(item => item.Code == code)?.Name ?? $"Google品詞 {code}";
        }
        return part.StartsWith("m:", StringComparison.Ordinal) ? $"Microsoft品詞 {part[2..]}" : part;
    }

    private sealed record ProviderRow(CloudBackend Backend, string Display);
    private sealed record ConnectionRow(CloudConnection? Connection, string Display);

    private sealed record DictionaryRow(DictionaryId Id, string Name, ImeDictionary? Dictionary, CloudBinding? Binding)
    {
        public string Display => Binding is null ? $"{Name}　同期対象外" : $"{Name}　同期名「{Binding.Name}」";
    }

    private sealed record ConflictRow(CloudConflict Conflict)
    {
        public string Display => $"{Conflict.Channel}　{Conflict.Choices.FirstOrDefault(item => item.Word is not null)?.Word?.Surface ?? "単語の削除"}";
    }

    private sealed record ChoiceRow(CloudChoice Choice)
    {
        public string Display => Choice.Word is { } word
            ? $"{word.Surface}（{word.Reading}）\n品詞　{DescribePart(word.Part)}" +
              (word.Comment.Length == 0 ? "" : $"\nコメント　{word.Comment}") +
              (word.Variant.Length == 0 ? "" : $"\n属性　{word.Variant}")
            : "削除";
    }
}
