using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;

namespace MyIDE;

// "속성" of a file in the solution explorer: the "Properties" tab of the group below the explorer,
// where "Git Changes" is too, that shows what the project file says of the file and lets it be changed.
public partial class MainWindow
{
    private static readonly string[] ItemTypes =
        ["Compile", "Content", "None", "EmbeddedResource", "Page", "Resource", "ApplicationDefinition", "ClCompile", "ClInclude"];

    // Values often given to an item, with what they are usually set to.
    private static readonly (string Name, string Text)[] CommonValues =
    [
        ("CopyToOutputDirectory", "PreserveNewest"), ("CopyToPublishDirectory", "PreserveNewest"), ("DependentUpon", ""),
        ("SubType", "Code"), ("Generator", ""), ("LastGenOutput", ""), ("Link", ""), ("LogicalName", ""), ("Visible", "false"),
        ("AutoGen", "True"), ("DesignTime", "True"), ("Pack", "true"), ("PackagePath", "")
    ];

    private int filePropertiesShown;

    // Whether "속성" can be shown for the node: a file that a project of the solution holds.
    private static bool HasFileProperties(ExplorerNode node) =>
        node is { IsFolder: false, PathHint: not null, SolutionEntryId: null, SourceProject.Path: { } project } &&
        Path.GetExtension(project).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

    // With the "Properties" tab in front, it shows what is selected in the explorer: the properties
    // of a file of a project, and nothing for anything else.
    private void FollowSelectionInProperties(ExplorerNode? node)
    {
        if (closing || PropertiesTab.IsChecked != true)
            return;
        node = node?.Original ?? node;
        if (node is not null && HasFileProperties(node))
        {
            ShowFileProperties(node, quiet: true);
            return;
        }
        filePropertiesShown++;
        FilePropertiesPane.Content = null;
        ShowLowerPane();
    }

    private async void ShowFileProperties(ExplorerNode node, bool quiet = false)
    {
        if (!HasFileProperties(node))
            return;
        var turn = ++filePropertiesShown;
        var (projectPath, filePath) = (node.SourceProject!.Path, Path.GetFullPath(node.PathHint!));
        FileItemProperties item;
        try
        {
            item = await FileItemProperties.ReadAsync(projectPath, filePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException or InvalidDataException)
        {
            Status.Text = $"{node.Name} · 속성을 읽을 수 없습니다. {error.Message}";
            return;
        }
        if (closing || turn != filePropertiesShown)
            return;

        FilePropertiesPane.Content = BuildFileProperties(item);
        // Following the selection, the tab may have been left meanwhile, and the status bar is not written over.
        if (quiet && PropertiesTab.IsChecked != true)
            return;
        PropertiesTab.IsChecked = true;
        ShowLowerPane();
        if (!quiet)
            Status.Text = $"{node.Name} · 속성";
    }

    private void CloseFileProperties()
    {
        filePropertiesShown++;
        FilePropertiesPane.Content = null;
        GitTab.IsChecked = true;
        ShowLowerPane();
    }

    private UIElement BuildFileProperties(FileItemProperties item)
    {
        var name = Path.GetFileName(item.FilePath);
        var close = new Button { Content = "✕", Padding = new Thickness(6, 1, 6, 1), ToolTip = "닫기" };
        System.Windows.Automation.AutomationProperties.SetName(close, "속성 창 닫기");
        close.Click += (_, _) => CloseFileProperties();
        DockPanel.SetDock(close, Dock.Right);
        var header = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            Child = new DockPanel
            {
                Children =
                {
                    close,
                    new TextBlock { Text = $"속성 · {name}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            }
        };
        header.SetResourceReference(Border.BackgroundProperty, "Brush30394A");
        DockPanel.SetDock(header, Dock.Top);

        TextBlock Dim(string text)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            block.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
            return block;
        }
        TextBox Box(string text, string label)
        {
            var box = new TextBox { Text = text, Padding = new Thickness(3, 2, 3, 2), VerticalContentAlignment = VerticalAlignment.Center };
            box.SetResourceReference(Control.BackgroundProperty, "Brush151922");
            box.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
            box.SetResourceReference(Control.BorderBrushProperty, "Brush373F50");
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            return box;
        }

        var relative = Path.GetRelativePath(Path.GetDirectoryName(item.ProjectPath)!, item.FilePath);
        var type = new ComboBox { MinWidth = 170, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(type, "항목 종류");
        foreach (var known in ItemTypes.Contains(item.ItemType) ? ItemTypes : [item.ItemType, .. ItemTypes])
            type.Items.Add(known);
        type.SelectedItem = item.ItemType;
        // An "Update" adds to an item of the kind it names; under another name it would add to nothing.
        type.IsEnabled = !item.ByUpdate;

        var rows = new StackPanel();
        void AddRow(string valueName, string text, bool isAttribute)
        {
            var remove = new Button { Content = "−", Width = 24, Margin = new Thickness(4, 0, 0, 0), ToolTip = "이 값을 지웁니다" };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"{valueName} 지우기");
            DockPanel.SetDock(remove, Dock.Right);
            var nameBox = Box(valueName, "이름");
            nameBox.Width = 150;
            nameBox.Tag = isAttribute;
            DockPanel.SetDock(nameBox, Dock.Left);
            var valueBox = Box(text, valueName.Length > 0 ? valueName : "값");
            valueBox.Margin = new Thickness(4, 0, 0, 0);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4), Children = { remove, nameBox, valueBox } };
            remove.Click += (_, _) => rows.Children.Remove(row);
            rows.Children.Add(row);
        }
        foreach (var value in item.Values)
            AddRow(value.Name, value.Text, value.IsAttribute);

        var add = new Button { Content = "+ 값 추가", Padding = new Thickness(8, 2, 8, 2) };
        add.Click += (_, _) =>
        {
            AddRow("", "", false);
            ((rows.Children[^1] as DockPanel)?.Children[1] as TextBox)?.Focus();
        };
        var common = new ComboBox { MinWidth = 150, Margin = new Thickness(6, 0, 0, 0), ToolTip = "자주 쓰는 값을 골라 추가합니다" };
        System.Windows.Automation.AutomationProperties.SetName(common, "자주 쓰는 값 추가");
        common.Items.Add("자주 쓰는 값…");
        foreach (var (valueName, _) in CommonValues)
            common.Items.Add(valueName);
        common.SelectedIndex = 0;
        common.SelectionChanged += (_, _) =>
        {
            if (common.SelectedIndex <= 0)
                return;
            var (valueName, text) = CommonValues[common.SelectedIndex - 1];
            common.SelectedIndex = 0;
            // One that is there already gets the keyboard instead of a second row.
            var existing = rows.Children.OfType<DockPanel>().FirstOrDefault(row => ((TextBox)row.Children[1]).Text.Trim() == valueName);
            if (existing is null)
            {
                AddRow(valueName, text, false);
                existing = (DockPanel)rows.Children[^1];
            }
            ((TextBox)existing.Children[2]).Focus();
            ((TextBox)existing.Children[2]).SelectAll();
        };

        var apply = new Button { Content = "적용", MinWidth = 72, Padding = new Thickness(8, 3, 8, 3) };
        var revert = new Button { Content = "되돌리기", MinWidth = 72, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        revert.Click += (_, _) => FilePropertiesPane.Content = BuildFileProperties(item);
        apply.Click += async (_, _) =>
        {
            var values = new List<FileItemProperties.Value>();
            foreach (var row in rows.Children.OfType<DockPanel>())
            {
                var (nameBox, valueBox) = ((TextBox)row.Children[1], (TextBox)row.Children[2]);
                var valueName = nameBox.Text.Trim();
                if (valueName.Length == 0 && valueBox.Text.Length == 0)
                    continue;
                bool valid;
                try { valid = XmlConvert.VerifyNCName(valueName) == valueName; }
                catch (Exception error) when (error is XmlException or ArgumentNullException) { valid = false; }
                if (!valid || valueName is "Include" or "Update" or "Remove" or "Exclude" or "Condition" ||
                    values.Any(value => value.Name == valueName))
                {
                    Status.Text = valueName.Length == 0 ? "값의 이름을 입력하세요."
                        : $"'{valueName}'은(는) 쓸 수 없는 이름이거나 두 번 적혀 있습니다.";
                    nameBox.Focus();
                    return;
                }
                values.Add(new FileItemProperties.Value(valueName, valueBox.Text, nameBox.Tag is true));
            }
            if (projectOperation is not null || renaming || solutionLoad is not null)
            {
                Status.Text = "다른 작업이 끝난 뒤에 적용하세요.";
                return;
            }
            try
            {
                var changed = await FileItemProperties.WriteAsync(item.ProjectPath, item.FilePath, (string)type.SelectedItem, values);
                var fresh = await FileItemProperties.ReadAsync(item.ProjectPath, item.FilePath);
                if (closing)
                    return;
                FilePropertiesPane.Content = BuildFileProperties(fresh);
                Status.Text = changed ? $"{name} · 속성을 {Path.GetFileName(item.ProjectPath)}에 저장했습니다."
                    : $"{name} · 바뀐 것이 없습니다.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException or InvalidDataException
                or EncoderFallbackException or ArgumentException)
            {
                Status.Text = $"{name} · 속성을 저장할 수 없습니다. {error.Message}";
            }
        };

        var state = !item.Recorded
            ? item.Sdk ? $"프로젝트 파일에 따로 기록되지 않은 항목입니다 (SDK가 <{item.ItemType}>(으)로 자동 포함). 값을 추가하거나 종류를 바꾸면 프로젝트 파일에 기록합니다."
                : "프로젝트 파일에 기록되지 않은 파일입니다. 적용하면 Include 항목으로 추가합니다."
            : $"<{item.ItemType} {(item.ByUpdate ? "Update" : "Include")}=\"{relative}\">(으)로 기록된 항목입니다.";
        var body = new StackPanel
        {
            Margin = new Thickness(8),
            Children =
            {
                Dim($"{Path.GetFileName(item.ProjectPath)} · {relative}"),
                new DockPanel
                {
                    Margin = new Thickness(0, 0, 0, 6),
                    Children = { new TextBlock { Text = "항목 종류:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, type }
                },
                Dim(state),
                new TextBlock { Text = "값 (XML 속성과 자식 노드):", Margin = new Thickness(0, 2, 0, 4) },
                rows,
                new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 10), Children = { add, common } },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { apply, revert } }
            }
        };
        return new DockPanel
        {
            Children = { header, new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body } }
        };
    }
}
