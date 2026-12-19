using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal static class ChoiceWindow
{
    public static int? Select(Window owner, string title, string message, params string[] choices)
    {
        int? selected = null;
        var window = new Window
        {
            Owner = owner, Title = AppInfo.WindowTitle(title), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, Width = 510, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new ScrollViewer
        {
            MaxHeight = Math.Clamp(owner.ActualHeight - 130, 160, 350),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
        });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (label, index) in choices.Select((label, index) => (label, index)))
        {
            var button = new Button { Content = label, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(4) };
            button.Click += (_, _) => { selected = index; window.DialogResult = true; };
            buttons.Children.Add(button);
        }
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(4) };
        buttons.Children.Add(cancel);
        window.Loaded += (_, _) => cancel.Focus();
        body.Children.Add(buttons);
        window.Content = body;
        window.ShowDialog();
        return selected;
    }
}
