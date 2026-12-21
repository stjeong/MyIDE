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

    // Asks for the line to go to (Ctrl+G); null when it was not given. A number past the last line
    // means the last line.
    public static int? AskLine(Window owner, int current, int last)
    {
        int? answer = null;
        var box = new TextBox { Text = current.ToString(), MinWidth = 220, Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(box, "줄 번호");
        var go = new Button { Content = "이동", IsDefault = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        var window = new Window
        {
            Title = "Go To Line", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    new TextBlock { Text = $"줄 번호 (1 - {last}):" }, box,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 14, 0, 0), Children = { go, cancel }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        // Only a number of a line can be accepted.
        box.TextChanged += (_, _) => go.IsEnabled = int.TryParse(box.Text.Trim(), out var line) && line >= 1;
        go.Click += (_, _) =>
        {
            if (int.TryParse(box.Text.Trim(), out var line) && line >= 1)
            {
                answer = Math.Min(line, last);
                window.Close();
            }
        };
        window.ShowDialog();
        return answer;
    }

    // A yes or no question with something to tick: null when it was not answered with 예, else
    // whether the box was ticked. "아니요" has the focus, as what is asked for takes something away.
    public static bool? AskWithOption(Window owner, string title, string question, string option, bool ticked = false)
    {
        bool? answer = null;
        var yes = Button("예");
        var no = Button("아니요");
        no.IsCancel = true;
        var box = new CheckBox { Content = option, IsChecked = ticked, Margin = new Thickness(0, 12, 0, 0) };
        box.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        System.Windows.Automation.AutomationProperties.SetName(box, option);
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
                    new StackPanel { MaxWidth = 560, Children = { new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap }, box } },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 18, 0, 0), Children = { yes, no }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => no.Focus();
        yes.Click += (_, _) =>
        {
            answer = box.IsChecked == true;
            window.Close();
        };
        window.ShowDialog();
        return answer;

        static Button Button(string caption) => new()
        {
            Content = caption, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
    }

    // A yes or no question about something that cannot be taken back: true when 예 was chosen.
    // "아니요" has the focus.
    public static bool Confirm(Window owner, string title, string question)
    {
        var answer = false;
        var yes = new Button { Content = "예", MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        var no = new Button { Content = "아니요", IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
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
                    new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 18, 0, 0), Children = { yes, no }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => no.Focus();
        yes.Click += (_, _) =>
        {
            answer = true;
            window.Close();
        };
        window.ShowDialog();
        return answer;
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

    // What wireless debugging needs to reach a device: the address and the code its "페어링 코드로
    // 기기 페어링" shows (none for a device paired before), and the address of its "무선 디버깅"
    // screen to connect to (none when adb finds the device by itself). null when cancelled.
    public static (string PairAddress, string Code, string ConnectAddress)? AskWirelessDevice(Window owner, string pairAddress)
    {
        (string, string, string)? answer = null;
        TextBox Box(string name, string text)
        {
            var box = new TextBox { Text = text, MinWidth = 260, Padding = new Thickness(4, 3, 4, 3), Margin = new Thickness(0, 4, 0, 10) };
            System.Windows.Automation.AutomationProperties.SetName(box, name);
            return box;
        }
        var pair = Box("페어링 주소", pairAddress);
        var code = Box("페어링 코드", "");
        var connect = Box("연결 주소", "");
        var ok = new Button { Content = "연결", MinWidth = 76, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button { Content = "취소", MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        ok.IsDefault = true;
        cancel.IsCancel = true;
        var window = new Window
        {
            Title = "무선 디버깅 기기 연결", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(16), MaxWidth = 460,
                Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                        Text = "기기의 \"개발자 옵션 > 무선 디버깅\"에서 \"페어링 코드로 기기 페어링\"을 눌러 나온 주소와 코드를 넣으세요. " +
                               "이미 페어링한 기기는 코드를 비워 두고 연결 주소만 넣으면 됩니다."
                    },
                    new TextBlock { Text = "페어링 주소 (IP 주소:포트):" }, pair,
                    new TextBlock { Text = "페어링 코드 (6자리):" }, code,
                    new TextBlock { Text = "연결 주소 (무선 디버깅 화면의 IP 주소:포트, 비워 두면 자동 검색):" }, connect,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 4, 0, 0), Children = { ok, cancel }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => (pair.Text.Length == 0 ? pair : code).Focus();
        // Either a code with the address it belongs to, or an address to connect to.
        void Check()
        {
            bool Address(string text) => System.Text.RegularExpressions.Regex.IsMatch(text.Trim(), @"^[\w.\-\[\]:]+:\d{1,5}$");
            var pairing = code.Text.Trim().Length > 0;
            ok.IsEnabled = (pairing ? Address(pair.Text) : Address(connect.Text)) && (connect.Text.Trim().Length == 0 || Address(connect.Text));
        }
        pair.TextChanged += (_, _) => Check();
        code.TextChanged += (_, _) => Check();
        connect.TextChanged += (_, _) => Check();
        Check();
        ok.Click += (_, _) =>
        {
            answer = (pair.Text.Trim(), code.Text.Trim(), connect.Text.Trim());
            window.Close();
        };
        window.ShowDialog();
        return answer;
    }

    // A message with 확인 alone, in the colors of the theme; detail is more about it, in smaller words.
    public static void Tell(Window owner, string title, string message, string? detail = null)
    {
        var ok = new Button
        {
            Content = "확인", IsDefault = true, IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0)
        };
        var text = new StackPanel { MaxWidth = 560 };
        text.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (detail is { Length: > 0 })
            text.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 8, 0, 0) });
        var window = new Window
        {
            Title = title, Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel { Margin = new Thickness(16), Children = { text, ok } }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => ok.Focus();
        ok.Click += (_, _) => window.Close();
        window.ShowDialog();
    }
}
