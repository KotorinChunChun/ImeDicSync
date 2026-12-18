using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ImeSync;

internal sealed class DictionarySearchWindow : Window
{
    internal sealed record Match(ImeDictionary Dictionary, DictionaryWord Word, string Part)
    {
        public string Source => $"{(Dictionary.Id.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{Dictionary.Name}」";
        public string Reading => Word.Reading;
        public string Surface => Word.Surface;
        public string Comment => Word.Comment;
    }

    private readonly DataGrid results = new() { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
        SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow };
    public Match? Selected { get; private set; }
    public string? Action { get; private set; }

    public DictionarySearchWindow(IReadOnlyList<ImeDictionary> dictionaries, IReadOnlyDictionary<ImeKind, IReadOnlyList<PartOfSpeech>> parts,
        string initialQuery)
    {
        Title = AppInfo.WindowTitle("全辞書を検索");
        Width = 850; Height = 550; MinWidth = 570; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var layout = new DockPanel { Margin = new Thickness(10) };
        var search = new TextBox { Text = initialQuery, Padding = new Thickness(7, 4, 7, 4), Margin = new Thickness(0, 0, 0, 5) };
        System.Windows.Automation.AutomationProperties.SetName(search, "全辞書の検索語");
        DockPanel.SetDock(search, Dock.Top); layout.Children.Add(search);
        var toolbar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(toolbar, Dock.Bottom); layout.Children.Add(toolbar);
        foreach (var (label, action) in new[] { ("辞書へ移動", "open"), ("編集", "edit"), ("コピー", "copy"), ("単語を削除", "delete") })
        {
            var button = new Button { Content = label, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(3), IsEnabled = false };
            button.Click += (_, _) => Choose(action);
            results.SelectionChanged += (_, _) => button.IsEnabled = results.SelectedItem is Match match &&
                (action == "open" || match.Dictionary.ExcludedEntryCount == 0);
            toolbar.Children.Add(button);
        }
        results.MouseDoubleClick += (_, _) => Choose("open");
        foreach (var (label, binding, width) in new[] { ("IME・辞書", "Source", 2.0), ("よみ", "Reading", 1.0),
                     ("単語", "Surface", 1.5), ("品詞", "Part", 1.0), ("コメント", "Comment", 1.5) })
            results.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(binding), Width = new DataGridLength(width, DataGridLengthUnitType.Star) });
        var all = dictionaries.SelectMany(dictionary => dictionary.Words.Select(word => new Match(dictionary, word,
            parts.GetValueOrDefault(dictionary.Id.Ime)?.FirstOrDefault(part => part.Code == word.PartOfSpeech)?.Name ?? $"品詞 {word.PartOfSpeech}"))).ToArray();
        void Update()
        {
            string query = DictionarySearch.Normalize(search.Text.Trim());
            results.ItemsSource = query.Length == 0 ? [] : all.Where(row => DictionarySearch.Matches(row.Word, row.Part, query)).ToArray();
        }
        search.TextChanged += (_, _) => Update();
        layout.Children.Add(results);
        Content = layout;
        Loaded += (_, _) => { search.Focus(); search.SelectAll(); };
        Update();
    }

    private void Choose(string action)
    {
        if (results.SelectedItem is not Match match) return;
        Selected = match;
        Action = action;
        DialogResult = true;
    }
}
