using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed class QuickRegistrationWindow : Window
{
    public LocalDictionaryState? Result { get; private set; }
    public DictionaryId? Registered { get; private set; }

    private sealed record Target(ImeDictionary Dictionary)
    {
        public string Label => $"{(Dictionary.Id.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{Dictionary.Name}」";
    }

    public QuickRegistrationWindow(LocalDictionaryService service, IReadOnlyList<ImeDictionary> dictionaries, DictionaryId? last)
    {
        Title = AppInfo.WindowTitle("単語を登録"); Width = 480; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; ShowInTaskbar = false;
        var body = new StackPanel { Margin = new Thickness(14) };
        var targets = dictionaries.Where(item => item.ExcludedEntryCount == 0).Select(item => new Target(item)).ToArray();
        var dictionary = new ComboBox { ItemsSource = targets, DisplayMemberPath = "Label" };
        var reading = new TextBox();
        var surface = new TextBox();
        var parts = new ComboBox { DisplayMemberPath = "Name" };
        var comment = new TextBox();
        Field("登録先", dictionary); var caption = Field("よみ", reading); Field("単語", surface); Field("品詞", parts); Field("コメント", comment);
        ReadingAutoFill.Attach(surface, reading, caption);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        body.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button { Content = "キャンセル", IsCancel = true, Margin = new Thickness(0, 5, 7, 0), Padding = new Thickness(8, 4, 8, 4) });
        var submit = new Button { Content = "登録", Margin = new Thickness(0, 5, 0, 0), Padding = new Thickness(8, 4, 8, 4), IsEnabled = false };
        actions.Children.Add(submit); body.Children.Add(actions); Content = body;
        bool saving = false;
        Closing += (_, args) => args.Cancel = saving;
        dictionary.SelectionChanged += async (_, _) =>
        {
            parts.ItemsSource = null;
            submit.IsEnabled = false;
            if (dictionary.SelectedItem is not Target item) return;
            try
            {
                var values = await service.GetPartsOfSpeechAsync(item.Dictionary.Id.Ime);
                if (dictionary.SelectedItem as Target != item) return;
                parts.ItemsSource = values;
                parts.SelectedItem = values.FirstOrDefault(part => part.Code == (item.Dictionary.Id.Ime == ImeKind.Microsoft ? 100 : 1))
                    ?? values.FirstOrDefault();
                submit.IsEnabled = parts.SelectedItem is not null;
            }
            catch (Exception error) { status.Text = error.Message; }
        };
        dictionary.SelectedItem = targets.FirstOrDefault(item => item.Dictionary.Id == last) ?? targets.FirstOrDefault();
        if (targets.Length == 0) status.Text = "登録できる辞書がありません。";
        Loaded += (_, _) => reading.Focus();
        submit.Click += async (_, _) =>
        {
            if (dictionary.SelectedItem is not Target target || parts.SelectedItem is not PartOfSpeech part) return;
            var id = target.Dictionary.Id;
            var word = DictionaryWordFormat.ForWrite(id.Ime, new DictionaryWord(reading.Text, surface.Text, part.Code, comment.Text));
            saving = true;
            body.IsEnabled = false;
            try
            {
                var next = await service.EditWordsAsync(id, target.Dictionary.Identity, [new(null, word)]);
                Registered = id; Result = next;
                saving = false;
                DialogResult = true;
            }
            catch (Exception error) { status.Text = error.Message; }
            finally { saving = false; body.IsEnabled = true; }
        };

        Label Field(string title, System.Windows.Controls.Control input)
        {
            var label = new Label { Content = title, Target = input, Padding = new Thickness(0, 0, 0, 3) };
            body.Children.Add(label);
            input.Margin = new Thickness(0, 0, 0, 7); input.Padding = new Thickness(6, 4, 6, 4);
            body.Children.Add(input);
            return label;
        }
    }
}
