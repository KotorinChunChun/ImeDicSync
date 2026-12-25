using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ImeSync;

/// <summary>Lets the user complete the readings of several selected words and register them together.</summary>
internal sealed class WordBatchWindow : Window
{
    public LocalDictionaryState? Result { get; private set; }
    public ImeDictionary? Target { get; private set; }
    public IReadOnlyList<DictionaryWord> Registered { get; private set; } = [];

    private sealed record Choice(ImeDictionary Dictionary)
    {
        public string Label => $"{(Dictionary.Id.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{Dictionary.Name}」";
    }

    public WordBatchWindow(LocalDictionaryService service, IReadOnlyList<ImeDictionary> dictionaries, DictionaryId? target,
        IReadOnlyList<SelectedWord> words, Func<string, string?> estimate)
    {
        Title = AppInfo.WindowTitle("選択した単語を登録"); Width = 560; MinWidth = 420; MinHeight = 160;
        SizeToContent = SizeToContent.Height; MaxHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; ShowInTaskbar = false;
        var body = new DockPanel { Margin = new Thickness(14) };
        var choices = dictionaries.Where(item => item.ExcludedEntryCount == 0).Select(item => new Choice(item)).ToArray();
        var dictionary = new ComboBox { ItemsSource = choices, DisplayMemberPath = "Label", Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(dictionary, "登録先");
        dictionary.SelectedItem = choices.FirstOrDefault(item => item.Dictionary.Id == target) ?? choices.FirstOrDefault();
        DockPanel.SetDock(dictionary, Dock.Top); body.Children.Add(dictionary);

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(7, 0, 0, 0) };
        var submit = new Button { Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(7, 0, 0, 0) };
        AutomationProperties.SetAutomationId(submit, "RegisterSelectedWords");
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(submit, Dock.Right); DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(submit); footer.Children.Add(cancel); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); body.Children.Add(footer);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Cell(new TextBlock { Text = "単語", FontWeight = FontWeights.SemiBold }, 0, 0);
        Cell(new TextBlock { Text = "よみ", FontWeight = FontWeights.SemiBold }, 0, 1);
        var rows = new List<(string Surface, CheckBox Use, TextBox Reading)>();
        foreach (var word in words)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = word.Surface, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = word.Surface };
            var use = new CheckBox { Content = label, IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var reading = new TextBox { Text = word.Reading ?? estimate(word.Surface) ?? "", Padding = new Thickness(6, 3, 6, 3) };
            AutomationProperties.SetName(use, word.Surface);
            AutomationProperties.SetName(reading, word.Surface + "のよみ");
            use.Checked += (_, _) => Count(); use.Unchecked += (_, _) => Count(); reading.TextChanged += (_, _) => Count();
            rows.Add((word.Surface, use, reading));
            Cell(use, rows.Count, 0); Cell(reading, rows.Count, 1);
        }
        body.Children.Add(new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = body;
        if (choices.Length == 0) status.Text = "登録できる辞書がありません。";
        Count();

        bool saving = false;
        Closing += (_, args) => args.Cancel = saving;
        Loaded += (_, _) =>
        {
            Activate();
            (rows.FirstOrDefault(row => row.Reading.Text.Length == 0).Reading ?? rows.FirstOrDefault().Reading)?.Focus();
        };
        submit.Click += async (_, _) =>
        {
            if (dictionary.SelectedItem is not Choice choice) return;
            var chosen = Chosen().Select(row => new SelectedWord(row.Surface, row.Reading.Text.Trim())).ToArray();
            var plan = SelectionWords.Plan(new(chosen, 0), choice.Dictionary, _ => null);
            if (plan.NeedsReading.Count + plan.Skipped > 0)
            {
                status.Text = $"長すぎる単語またはよみがあります。{plan.NeedsReading.FirstOrDefault()?.Surface}";
                return;
            }
            if (plan.Ready.Count == 0) { status.Text = "選んだ単語はすべて登録済みです。"; return; }
            saving = true; body.IsEnabled = false;
            try
            {
                Result = await service.EditWordsAsync(choice.Dictionary.Id, choice.Dictionary.Identity,
                    plan.Ready.Select(word => new WordChange(null, word)).ToArray());
                Target = choice.Dictionary; Registered = plan.Ready;
                saving = false;
                DialogResult = true;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { status.Text = error.Message; }
            finally { saving = false; body.IsEnabled = true; }
        };

        IEnumerable<(string Surface, CheckBox Use, TextBox Reading)> Chosen() =>
            rows.Where(row => row.Use.IsChecked == true && !string.IsNullOrWhiteSpace(row.Reading.Text));
        void Count()
        {
            int count = Chosen().Count();
            submit.Content = $"{count:N0}語を登録";
            submit.IsEnabled = count > 0 && choices.Length > 0;
        }
        void Cell(FrameworkElement element, int row, int column)
        {
            element.Margin = new Thickness(element.Margin.Left, 0, element.Margin.Right, 4);
            Grid.SetRow(element, row); Grid.SetColumn(element, column); grid.Children.Add(element);
        }
    }
}
