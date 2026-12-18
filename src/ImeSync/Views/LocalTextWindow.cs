using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed class LocalTextWindow : Window
{
    private readonly TextBox input;
    public string Value => input.Text;

    public LocalTextWindow(Window owner, string title, string caption, string current)
    {
        Owner = owner; Title = AppInfo.WindowTitle(title); Width = 440; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(14) };
        input = new TextBox { Text = current, MaxLength = 48, Padding = new Thickness(5), Margin = new Thickness(0, 4, 0, 9) };
        panel.Children.Add(new Label { Content = caption, Target = input });
        panel.Children.Add(input);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(10, 4, 10, 4) };
        save.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) });
        panel.Children.Add(buttons); Content = panel;
        Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
    }
}
