using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyIDE;

// "도움말" / "정보": what the program is and which version of it runs.
public partial class MainWindow
{
    // The version of the csproj, without what the build adds after it: "0.1.125+commit".
    private static readonly string AppVersion = ReadVersion();

    // What the title bar begins with: "MyIDE 0.1.155".
    private static string AppTitle => (AppVersion.Length > 0 ? $"MyIDE {AppVersion}" : "MyIDE") +
        (newerRelease is { } release ? $" (새 버전 {release.Name} 있음)" : "");

    private static string ReadVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "";
        return version.IndexOf('+') is var plus and > 0 ? version[..plus] : version;
    }

    private void ShowAbout(object sender, RoutedEventArgs e)
    {
        var version = AppVersion;

        var close = new Button
        {
            Content = "확인", IsDefault = true, IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0)
        };
        var window = new Window
        {
            Title = "MyIDE 정보", Owner = this, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(20, 18, 20, 16),
                Children =
                {
                    new TextBlock { Text = "MyIDE", FontSize = 22, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = $"버전 {version}", Margin = new Thickness(0, 4, 0, 0) },
                    new TextBlock
                    {
                        Text = "C# 솔루션과 Python · Go 폴더 프로젝트를 위한 개발 환경", Margin = new Thickness(0, 12, 0, 0),
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 420
                    },
                    new TextBlock
                    {
                        Text = $"{RuntimeInformation.FrameworkDescription} · {RuntimeInformation.ProcessArchitecture}\n{Environment.ProcessPath}",
                        Margin = new Thickness(0, 12, 0, 0), Opacity = 0.7, TextWrapping = TextWrapping.Wrap, MaxWidth = 420
                    },
                    close
                }
            }
        };
        window.SetResourceReference(BackgroundProperty, "Brush202633");
        window.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) => close.Focus();
        close.Click += (_, _) => window.Close();
        window.ShowDialog();
    }
}
