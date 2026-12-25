using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Win32;

namespace MyIDE;

// "도구 > 확장 > 확장 관리": the extensions that are installed, with their version and where they
// are; one is added from a DLL, which is copied under the folder of the extensions, or removed.
internal sealed class ExtensionsWindow : Window
{
    private readonly ListBox list = new() { BorderThickness = new Thickness(0), MinHeight = 180 };
    private readonly Button remove = new() { Content = "삭제", MinWidth = 80, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
    private readonly TextBlock note = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    // Reads the extensions again, after one was added or removed.
    private readonly Action reload;

    public ExtensionsWindow(Action reload)
    {
        this.reload = reload;
        Title = "확장 관리";
        Width = 760;
        Height = 380;
        MinWidth = 480;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UseLayoutRounding = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "Brush202633");
        SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        list.SetResourceReference(BackgroundProperty, "Brush151922");
        list.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        note.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
        System.Windows.Automation.AutomationProperties.SetName(list, "설치된 확장");
        Grid.SetIsSharedSizeScope(list, true);
        list.ItemContainerStyle = RowStyle;
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => remove.IsEnabled = list.SelectedItem is ListBoxItem { Tag: LoadedExtension };

        var add = new Button { Content = "추가…", MinWidth = 80, Padding = new Thickness(8, 4, 8, 4),
            ToolTip = "확장 DLL을 골라 확장 폴더에 복사해 설치합니다." };
        add.Click += (_, _) => Add();
        remove.Click += (_, _) => Remove();
        var close = new Button { Content = "닫기", IsCancel = true, IsDefault = true, MinWidth = 80, Padding = new Thickness(8, 4, 8, 4) };
        close.Click += (_, _) => Close();

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(add);
        left.Children.Add(remove);
        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(close, Dock.Right);
        buttons.Children.Add(close);
        buttons.Children.Add(left);

        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(note, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(note);
        root.Children.Add(list);
        Content = root;
        Fill();
    }

    // The rows have text of several colors, a link among them: the selected one gets the pale
    // background of a selection without focus, on which all of them can be read in either theme.
    private static readonly Style RowStyle = (Style)System.Windows.Markup.XamlReader.Parse("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ListBoxItem">
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="ListBoxItem">
                        <Border x:Name="Back" Background="Transparent" Padding="4,2">
                            <ContentPresenter/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Back" Property="Background" Value="{DynamicResource Brush2B3444}"/>
                            </Trigger>
                            <Trigger Property="IsSelected" Value="True">
                                <Setter TargetName="Back" Property="Background" Value="{DynamicResource Brush344956}"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
        """);

    private void Fill(string? select = null)
    {
        list.Items.Clear();
        list.Items.Add(new ListBoxItem { Content = Row(Header("이름"), Header("버전"), Header("경로")), IsEnabled = false, Focusable = false });
        foreach (var extension in Extensions.Loaded.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            var link = new Hyperlink(new Run(extension.Name)) { ToolTip = "설치된 폴더 열기" };
            link.SetResourceReference(TextElement.ForegroundProperty, "BrushSyntaxUrl");
            link.Click += (_, _) => OpenFolder(Path.GetDirectoryName(extension.Path)!, extension.Path);
            var name = new TextBlock(link);
            var version = new TextBlock { Text = extension.Problem is null ? Extensions.VersionOf(extension.Path) : "로드 실패" };
            var path = new TextBlock { Text = extension.Path, TextTrimming = TextTrimming.CharacterEllipsis };
            path.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
            FrameworkElement? update = null;
            if (Extensions.UpdateOf(extension) is { } source)
            {
                var button = new Button
                {
                    Content = "업데이트", Padding = new Thickness(8, 1, 8, 1),
                    ToolTip = $"{source}\n버전 {Extensions.VersionOf(source)} · {File.GetLastWriteTime(source):yyyy-MM-dd HH:mm:ss}\n설치했던 곳에 새 버전이 있습니다. 누르면 다시 설치합니다."
                };
                button.Click += (_, _) => Update(extension, source);
                update = button;
            }
            var item = new ListBoxItem
            {
                Content = Row(name, version, path, update), Tag = extension,
                ToolTip = extension.Problem is { } problem ? $"{extension.Path}\n로드하지 못했습니다: {problem}"
                    : $"{extension.Path}\n동작하는 파일: {extension.Files}"
            };
            list.Items.Add(item);
            if (StringComparer.OrdinalIgnoreCase.Equals(extension.Name, select))
                list.SelectedItem = item;
        }
        var folder = new Hyperlink(new Run(Extensions.Directory)) { ToolTip = "확장 폴더 열기" };
        folder.SetResourceReference(TextElement.ForegroundProperty, "BrushSyntaxUrl");
        folder.Click += (_, _) => OpenFolder(Extensions.Directory, null);
        note.Inlines.Clear();
        note.Inlines.Add(Extensions.Loaded.Count == 0
            ? "설치된 확장이 없습니다. \"추가…\"로 확장 DLL을 고르면 확장 폴더 아래에 복사해 설치합니다. 확장 폴더: " : "확장 폴더: ");
        note.Inlines.Add(folder);
    }

    private void Update(LoadedExtension extension, string source)
    {
        if (Extensions.Check(source) is { } problem)
        {
            MessageBox.Show(this, $"{source}은(는) MyIDE 확장이 아닙니다.\n\n{problem}", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Extensions.Install(source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            MessageBox.Show(this, $"확장을 업데이트할 수 없습니다.\n\n{error.Message}", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        reload();
        Fill(extension.Name);
    }

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold };

    private static Grid Row(UIElement name, UIElement version, UIElement path, UIElement? update = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "Name", MinWidth = 120 });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "Version", MinWidth = 70 });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var column = 0;
        foreach (var cell in new[] { name, version, path, update })
        {
            if (cell is FrameworkElement element)
            {
                element.Margin = new Thickness(column == 0 ? 0 : 16, 2, 0, 2);
                element.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(element, column);
                row.Children.Add(element);
            }
            column++;
        }
        return row;
    }

    // In TinyExplorer when it is there, as the folders of the explorer are opened.
    private void OpenFolder(string folder, string? file)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(MainWindow.FolderCommand(folder, File.Exists(file) ? file : null))?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "확장 관리", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Add()
    {
        var dialog = new OpenFileDialog { Title = "확장 DLL 선택", Filter = "확장 DLL (*.dll)|*.dll", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true)
            return;
        var file = dialog.FileName;
        var name = Path.GetFileNameWithoutExtension(file);
        if (Extensions.Check(file) is { } problem)
        {
            MessageBox.Show(this, $"{Path.GetFileName(file)}은(는) MyIDE 확장이 아닙니다.\n\n{problem}", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var target = Extensions.FolderOf(name);
        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), target))
        {
            MessageBox.Show(this, $"{name}은(는) 이미 확장 폴더에 있는 파일입니다.", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Directory.Exists(target) &&
            ThemedQuestion.Ask(this, "확장 관리", $"{name} 확장이 이미 설치되어 있습니다. 덮어쓸까요?", target) != true)
            return;
        try
        {
            Extensions.Install(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            MessageBox.Show(this, $"확장을 설치할 수 없습니다.\n\n{error.Message}", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        reload();
        Fill(name);
    }

    private void Remove()
    {
        if (list.SelectedItem is not ListBoxItem { Tag: LoadedExtension extension })
            return;
        var removed = Extensions.RemovalOf(extension);
        if (ThemedQuestion.Ask(this, "확장 관리", $"{extension.Name} 확장을 삭제할까요?",
                $"{removed}\n\n{(Directory.Exists(removed) ? "이 폴더와 그 안의 파일을 모두 지웁니다." : "이 파일을 지웁니다.")}") != true)
            return;
        try
        {
            Extensions.Uninstall(extension);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"확장을 삭제할 수 없습니다.\n\n{error.Message}", "확장 관리", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        reload();
        Fill();
    }
}
