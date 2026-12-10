using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class CloudJoinWindow : Window
{
    private readonly LocalDictionaryService service;
    private CloudJoinChoices? choices;
    private CloudJoinPreview? preview;
    private bool busy;
    private bool rendering = true;

    private sealed record Option<T>(T Value, string Name);

    public CloudJoinWindow(LocalDictionaryService service)
    {
        this.service = service;
        InitializeComponent();
        Title = AppInfo.WindowTitle("同期辞書に参加");
        ImePicker.ItemsSource = new Option<ImeKind>[]
        {
            new(ImeKind.Microsoft, "Microsoft IME"),
            new(ImeKind.Google, "Google日本語入力")
        };
        ImePicker.SelectedIndex = 0;
        rendering = false;
        UpdateControls();
    }

    public bool Joined { get; private set; }

    private CloudJoinChannel? Channel => (ChannelPicker.SelectedItem as Option<CloudJoinChannel>)?.Value;
    private ImeKind Ime => ((Option<ImeKind>)ImePicker.SelectedItem).Value;
    private DictionaryId? Target => (TargetPicker.SelectedItem as Option<DictionaryId?>)?.Value;
    private bool CanPreview => Channel is { JoinedHere: false } &&
        (Target is not null || !string.IsNullOrWhiteSpace(NameInput.Text));

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await LoadChoices();

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadChoices();

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = busy;

    private async Task LoadChoices()
    {
        await RunAction("同期先の辞書を取得しています…", async () =>
        {
            choices = null;
            preview = null;
            ChannelPicker.ItemsSource = null;
            EndpointText.Text = "";
            RefreshTargets();
            choices = await service.GetCloudJoinChoicesAsync();
            rendering = true;
            try
            {
                EndpointText.Text = choices.Destination;
                ChannelPicker.ItemsSource = choices.Channels.Select(channel =>
                    new Option<CloudJoinChannel>(channel, channel.JoinedHere ? $"{channel.Name}（参加済み）" : channel.Name)).ToArray();
                var first = choices.Channels.Select((channel, index) => (channel, index))
                    .FirstOrDefault(item => !item.channel.JoinedHere, (channel: null!, index: -1));
                ChannelPicker.SelectedIndex = first.index >= 0 ? first.index : choices.Channels.Count > 0 ? 0 : -1;
                NameInput.Text = Channel?.Name ?? "";
                RefreshTargets();
            }
            finally
            {
                rendering = false;
            }
            Status.Text = choices.Channels.Count == 0 ? "同期先の一覧に辞書がありません。送信元PCで辞書の同期後に再取得してください。" :
                choices.Channels.All(channel => channel.JoinedHere) ? "表示されている同期辞書にはすべて参加済みです。" : "";
        });
    }

    private void RefreshTargets()
    {
        var eligible = (choices?.Dictionaries ?? []).Where(dictionary => dictionary.Id.Ime == Ime)
            .OrderBy(dictionary => dictionary.Name, StringComparer.CurrentCulture).ToArray();
        var duplicateNames = eligible.GroupBy(dictionary => dictionary.Name).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet();
        TargetPicker.ItemsSource = new Option<DictionaryId?>[] { new(null, "新しい辞書") }
            .Concat(eligible.Select(dictionary => new Option<DictionaryId?>(dictionary.Id, duplicateNames.Contains(dictionary.Name)
                ? $"{dictionary.Name}（{dictionary.Id.Value}）" : dictionary.Name))).ToArray();
        TargetPicker.SelectedIndex = 0;
    }

    private void Channel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (rendering)
        {
            return;
        }
        NameInput.Text = Channel?.Name ?? "";
        InvalidatePreview();
    }

    private void Ime_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (rendering)
        {
            return;
        }
        RefreshTargets();
        InvalidatePreview();
    }

    private void Target_Changed(object sender, SelectionChangedEventArgs e) => InvalidatePreview();
    private void Draft_Changed(object sender, RoutedEventArgs e) => InvalidatePreview();

    private void InvalidatePreview()
    {
        if (rendering || busy)
        {
            return;
        }
        preview = null;
        Status.Text = Channel?.JoinedHere == true ? "このPCは選んだ同期辞書に参加済みです。" : "";
        UpdateControls();
    }

    private void UpdateControls()
    {
        Inputs.IsEnabled = !busy && !Joined;
        CloseButton.IsEnabled = !busy;
        PreviewButton.IsEnabled = !busy && !Joined && CanPreview;
        ApplyButton.IsEnabled = !busy && !Joined && preview is not null;
        NameFields.Visibility = Target is null ? Visibility.Visible : Visibility.Collapsed;
        IncludeExisting.Visibility = Target is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private CloudJoinRequest Request() =>
        new(Channel!.Name, Ime, Target, Target is null ? NameInput.Text : null, Target is not null && IncludeExisting.IsChecked == true);

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        await RunAction("初回の反映件数を確認しています…", async () =>
        {
            preview = null;
            preview = await service.PreviewCloudJoinAsync(Request());
            Status.Text = FormatWithMessages($"「{preview.Dictionary}」の初回同期\n" +
                $"送信 {preview.Send}件　受信 {preview.Receive}件　同じ内容 {preview.AlreadyShared}件　手元に保持 {preview.RetainedLocally}件",
                preview.Messages);
        });
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (preview is not { } expected)
        {
            return;
        }
        await RunAction("同期辞書に参加しています…", async () =>
        {
            preview = null;
            var result = await service.JoinCloudDictionaryAsync(Request(), expected.Fingerprint);
            Joined = true;
            var pending = result.Pending ? "　残りは次回の同期で再試行します。" : "";
            Status.Text = FormatWithMessages($"同期辞書に参加しました。送信 {result.Sent}件　辞書で確認した受信 {result.Received}件{pending}",
                result.Messages);
        });
    }

    private async Task RunAction(string pending, Func<Task> action)
    {
        if (busy)
        {
            return;
        }
        busy = true;
        UpdateControls();
        Status.Text = pending;
        try
        {
            await action();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = error.Message;
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
    }

    private static string FormatWithMessages(string status, IReadOnlyList<string> messages) =>
        string.Join(Environment.NewLine, messages.Prepend(status));
}
