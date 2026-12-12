using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace MyIDE;

// A project file that is opened by itself: the solution that holds it is looked for in the folders
// above it, and written when there is none.
internal static partial class ProjectSolution
{
    public static bool IsProjectFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".vcxproj";

    // The nearest .sln, in the folder of the project or one above it, that has the project.
    public static string? FindRegistering(string projectPath)
    {
        projectPath = Path.GetFullPath(projectPath);
        for (var directory = Path.GetDirectoryName(projectPath); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            string[] solutions;
            try
            {
                solutions = Directory.GetFiles(directory, "*.sln");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var solution in solutions.Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Registers(solution, directory, projectPath))
                    return solution;
            }
        }
        return null;
    }

    private static bool Registers(string solution, string directory, string projectPath)
    {
        try
        {
            foreach (var line in File.ReadLines(solution))
            {
                if (SolutionLoader.ProjectLine().Match(line) is not { Success: true } match)
                    continue;
                try
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(
                            Path.GetFullPath(Path.Combine(directory, match.Groups["path"].Value)), projectPath))
                        return true;
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    [GeneratedRegex("""<ProjectGuid>\s*\{?(?<id>[0-9A-Fa-f-]{36})\}?\s*</ProjectGuid>""")]
    private static partial Regex ProjectGuid();

    [GeneratedRegex("""<ProjectConfiguration\s+Include\s*=\s*"(?<name>[^"|]+)\|(?<platform>[^"]+)"|==\s*'(?<name>[^'|$]+)\|(?<platform>[^'$]+)'""")]
    private static partial Regex ConfigurationPair();

    [GeneratedRegex("""<(?<what>Configurations|Platforms)>(?<list>[^<]*)</""")]
    private static partial Regex ConfigurationList();

    [GeneratedRegex(""""<ProjectReference\s+Include\s*=\s*"(?<path>[^"$*]+)["]"""")]
    private static partial Regex ProjectReference();

    [GeneratedRegex("""<Project\s[^>]*\bSdk\s*=|<Sdk\s|<Import\s[^>]*\bSdk\s*=""")]
    private static partial Regex SdkStyle();

    private sealed record Entry(string Path, string Name, Guid Id, string Type, List<(string Name, string Platform)> Pairs);

    // The project and the projects it refers to, each with the configurations it has itself.
    private static List<Entry> Collect(string projectPath)
    {
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var waiting = new Queue<string>([Path.GetFullPath(projectPath)]);
        while (waiting.TryDequeue(out var path))
        {
            if (!seen.Add(path))
                continue;
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The project asked for has to be readable; one it refers to is left out.
                if (entries.Count == 0)
                    throw;
                continue;
            }
            var native = Path.GetExtension(path).Equals(".vcxproj", StringComparison.OrdinalIgnoreCase);
            var pairs = ConfigurationPair().Matches(text)
                .Select(match => (Name: match.Groups["name"].Value.Trim(), Platform: match.Groups["platform"].Value.Trim()))
                .Where(pair => pair.Name.Length > 0 && pair.Platform.Length > 0).ToList();
            if (!native)
            {
                // An SDK project names them in two lists, or has the usual ones.
                var lists = ConfigurationList().Matches(text).ToLookup(match => match.Groups["what"].Value,
                    match => match.Groups["list"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                var names = lists["Configurations"].SelectMany(list => list).ToList();
                var platforms = lists["Platforms"].SelectMany(list => list).ToList();
                if (pairs.Count == 0 || names.Count > 0 || platforms.Count > 0)
                {
                    if (names.Count == 0)
                        names = pairs.Count > 0 ? [.. pairs.Select(pair => pair.Name)] : ["Debug", "Release"];
                    if (platforms.Count == 0)
                        platforms = pairs.Count > 0 ? [.. pairs.Select(pair => pair.Platform)] : ["AnyCPU"];
                    pairs = [.. from name in names from platform in platforms select (name, platform)];
                }
            }
            pairs = [.. pairs.DistinctBy(pair => (pair.Name.ToUpperInvariant(), pair.Platform.ToUpperInvariant()))];
            if (pairs.Count == 0)
                pairs = [("Debug", native ? "x64" : "AnyCPU"), ("Release", native ? "x64" : "AnyCPU")];
            var id = ProjectGuid().Match(text) is { Success: true } stated && Guid.TryParse(stated.Groups["id"].Value, out var parsed)
                ? parsed : Guid.NewGuid();
            var type = native ? "8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942"
                : SdkStyle().IsMatch(text) ? "9A19103F-16F7-4668-BE54-9A1E7A4F7556" : "FAE04EC0-301F-11D3-BF4B-00C04F79EFBC";
            entries.Add(new Entry(path, Path.GetFileNameWithoutExtension(path), id, type, pairs));

            foreach (Match reference in ProjectReference().Matches(text))
            {
                try
                {
                    var other = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, reference.Groups["path"].Value.Trim()));
                    if (IsProjectFile(other) && File.Exists(other))
                        waiting.Enqueue(other);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
        }
        return entries;
    }

    // The name a solution gives a platform of a project: "Any CPU" for AnyCPU, x86 for Win32.
    private static string SolutionPlatform(string platform) =>
        platform.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase) ? "Any CPU"
        : platform.Equals("Win32", StringComparison.OrdinalIgnoreCase) ? "x86" : platform;

    // Writes a solution with the project, the projects it refers to and the configurations of the
    // project.
    public static void Write(string solutionPath, string projectPath)
    {
        var entries = Collect(projectPath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        Directory.CreateDirectory(directory);
        var text = new StringBuilder();
        text.Append("\r\nMicrosoft Visual Studio Solution File, Format Version 12.00\r\n");
        text.Append("# Visual Studio Version 17\r\nVisualStudioVersion = 17.0.31903.59\r\nMinimumVisualStudioVersion = 10.0.40219.1\r\n");
        foreach (var entry in entries)
        {
            text.Append($"Project(\"{{{entry.Type}}}\") = \"{entry.Name}\", \"{Path.GetRelativePath(directory, entry.Path)}\", \"{Braced(entry.Id)}\"\r\n");
            text.Append("EndProject\r\n");
        }
        var solutionPairs = entries[0].Pairs.Select(pair => (pair.Name, Platform: SolutionPlatform(pair.Platform)))
            .DistinctBy(pair => (pair.Name.ToUpperInvariant(), pair.Platform.ToUpperInvariant())).ToList();
        text.Append("Global\r\n\tGlobalSection(SolutionConfigurationPlatforms) = preSolution\r\n");
        foreach (var (name, platform) in solutionPairs)
            text.Append($"\t\t{name}|{platform} = {name}|{platform}\r\n");
        text.Append("\tEndGlobalSection\r\n\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\r\n");
        foreach (var entry in entries)
        {
            foreach (var (name, platform) in solutionPairs)
            {
                // What the project has of that name; else the nearest it has.
                var named = entry.Pairs.Where(pair => pair.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (named.Count == 0)
                    named = entry.Pairs;
                var match = named.FirstOrDefault(pair => SolutionPlatform(pair.Platform).Equals(platform, StringComparison.OrdinalIgnoreCase));
                var chosen = match.Name is null ? named[0] : match;
                // A C# project is named with "Any CPU" here too; a C++ one with its own platform.
                var own = entry.Type.StartsWith("8BC9", StringComparison.Ordinal) ? chosen.Platform
                    : chosen.Platform.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase) ? "Any CPU" : chosen.Platform;
                text.Append($"\t\t{Braced(entry.Id)}.{name}|{platform}.ActiveCfg = {chosen.Name}|{own}\r\n");
                text.Append($"\t\t{Braced(entry.Id)}.{name}|{platform}.Build.0 = {chosen.Name}|{own}\r\n");
            }
        }
        text.Append("\tEndGlobalSection\r\n\tGlobalSection(SolutionProperties) = preSolution\r\n\t\tHideSolutionNode = FALSE\r\n\tEndGlobalSection\r\nEndGlobal\r\n");
        File.WriteAllText(solutionPath, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        static string Braced(Guid id) => id.ToString("B").ToUpperInvariant();
    }

    // Tells that the project has no solution and asks where one is to be made. The path of the
    // solution that was written, or null when the user gave up.
    public static string? AskAndCreate(Window owner, string projectPath)
    {
        string? created = null;
        var directory = new TextBox { Padding = new Thickness(4), Text = Path.GetDirectoryName(projectPath) };
        var name = new TextBox { Padding = new Thickness(4), Text = Path.GetFileNameWithoutExtension(projectPath) };
        var browse = new Button { Content = "찾아보기…", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        var accept = new Button { Content = "확인", IsDefault = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(directory, "SolutionDirectory");
        System.Windows.Automation.AutomationProperties.SetAutomationId(name, "SolutionName");
        var directoryRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        directoryRow.Children.Add(browse);
        directoryRow.Children.Add(directory);
        var nameRow = new DockPanel();
        var extension = new TextBlock { Text = ".sln", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Opacity = 0.75 };
        DockPanel.SetDock(extension, Dock.Right);
        nameRow.Children.Add(extension);
        nameRow.Children.Add(name);
        var window = new Window
        {
            Title = "솔루션 만들기", Owner = owner, Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock
                    {
                        Text = "이 프로젝트를 등록한 솔루션(.sln) 파일이 없습니다. 솔루션을 새로 하나 만들어 프로젝트를 등록해야 합니다.",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock { Text = projectPath, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Opacity = 0.75 },
                    new TextBlock { Text = "솔루션을 만들 디렉터리", Margin = new Thickness(0, 14, 0, 4) },
                    directoryRow,
                    new TextBlock { Text = "솔루션 이름", Margin = new Thickness(0, 10, 0, 4) },
                    nameRow,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 18, 0, 0), Children = { accept, cancel }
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
            name.Focus();
            name.SelectAll();
        };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "솔루션을 만들 디렉터리 선택" };
            if (Directory.Exists(directory.Text.Trim()))
                dialog.InitialDirectory = directory.Text.Trim();
            if (dialog.ShowDialog(window) == true)
                directory.Text = dialog.FolderName;
        };
        accept.Click += (_, _) =>
        {
            var folder = directory.Text.Trim().Trim('"');
            var file = name.Text.Trim();
            if (file.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                file = file[..^4];
            if (!Path.IsPathFullyQualified(folder))
            {
                Warn("디렉터리의 전체 경로를 입력하거나 \"찾아보기…\"로 선택하세요.", directory);
                return;
            }
            if (file.Length == 0 || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                Warn("솔루션 이름으로 쓸 수 없는 이름입니다.", name);
                return;
            }
            var path = Path.Combine(folder, file + ".sln");
            if (File.Exists(path) && MessageBox.Show(window, $"{path}\n\n같은 이름의 솔루션 파일이 이미 있습니다. 덮어쓰시겠습니까?",
                    window.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                Write(path, projectPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Warn(error.Message, directory);
                return;
            }
            created = path;
            window.Close();
        };
        window.ShowDialog();
        return created;

        void Warn(string message, Control field)
        {
            MessageBox.Show(window, message, window.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            field.Focus();
        }
    }
}
