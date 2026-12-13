using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyIDE;

// A question with 예 / 아니요 / 취소, in the colors of the theme as a system message box is not.
internal static class ThemedQuestion
{
    // A message with one thing to do about it: true when the button named action was chosen.
    public static bool Offer(Window owner, string title, string message, string detail, string action)
    {
        var chosen = false;
        var act = Button(action);
        var close = Button("닫기");
        act.IsDefault = true;
        close.IsCancel = true;
        var note = new TextBox
        {
            Text = detail, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap
        };
        note.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        var window = new Window
        {
            Title = title, Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    new StackPanel { MaxWidth = 560, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, note } },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 18, 0, 0), Children = { act, close }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => act.Focus();
        act.Click += (_, _) =>
        {
            chosen = true;
            window.Close();
        };
        window.ShowDialog();
        return chosen;

        static Button Button(string caption) => new()
        {
            Content = caption, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
    }

    // true: 예. false: 아니요. null: 취소, or the window was closed.
    public static bool? Ask(Window owner, string title, string question, string? detail = null)
    {
        bool? answer = null;
        var yes = Button("예");
        var no = Button("아니요");
        var cancel = Button("취소");
        yes.IsDefault = true;
        cancel.IsCancel = true;
        var text = new StackPanel { MaxWidth = 560 };
        text.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
        if (detail is not null)
        {
            text.Children.Add(new TextBlock
            {
                Text = detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Opacity = 0.75
            });
        }
        var window = new Window
        {
            Title = title, Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    text,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 18, 0, 0), Children = { yes, no, cancel }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => yes.Focus();
        yes.Click += (_, _) => Close(true);
        no.Click += (_, _) => Close(false);
        window.ShowDialog();
        return answer;

        void Close(bool value)
        {
            answer = value;
            window.Close();
        }

        static Button Button(string caption) => new()
        {
            Content = caption, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
    }
}
