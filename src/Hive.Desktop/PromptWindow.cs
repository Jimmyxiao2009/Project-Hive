using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;

namespace Hive.Desktop;

public static class PromptWindow
{
    public static async Task<string?> AskAsync(Window owner, string title, string label, string initial = "")
    {
        var window = new Window { Title = title, Width = 460, Height = 190, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var input = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 12) };
        var send = new Button { Content = "确认", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var buttons = new Grid { ColumnDefinitions = new Avalonia.Controls.ColumnDefinitions("*,*") }; buttons.Children.Add(cancel); buttons.Children.Add(send); Grid.SetColumn(send, 1);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(input); panel.Children.Add(buttons); window.Content = panel;
        string? result = null;
        cancel.Click += (_, _) => window.Close();
        send.Click += (_, _) => { result = input.Text; window.Close(); };
        input.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { result = input.Text; window.Close(); } };
        await window.ShowDialog(owner); return result;
    }
}
