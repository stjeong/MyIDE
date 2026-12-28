using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// "Add" of a C++ project: "New Item...", "Existing Item..." and "Class...".
public partial class MainWindow
{
    private async void AddNativeItem(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode { PathHint: { } projectPath } project } menu ||
            activeSolution is not { Root.PathHint: { } solutionPath } solution || !NativeProject.Is(projectPath) ||
            solutionLoad is not null || projectOperation is not null || renaming)
            return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var newline = Environment.NewLine;
        // The files to write, and the files to name in the project.
        var texts = new List<(string Path, string Text)>();
        var files = new List<string>();
        switch (menu.Uid)
        {
            case "NativeExistingItem":
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = $"Add Existing Item - {project.Name}", CheckFileExists = true, Multiselect = true,
                    Filter = "C++ 파일 (*.cpp;*.c;*.cc;*.cxx;*.h;*.hpp;*.hxx;*.inl;*.rc)|*.cpp;*.c;*.cc;*.cxx;*.h;*.hpp;*.hxx;*.inl;*.rc|모든 파일 (*.*)|*.*",
                    InitialDirectory = Directory.Exists(directory) ? directory : null
                };
                if (dialog.ShowDialog(this) != true)
                    return;
                files.AddRange(dialog.FileNames);
                break;
            case "NativeNewItem":
                if (AskNativeItem(project.Name, directory) is not { } name)
                    return;
                var isHeader = NativeProjectItems.ItemType(name) == "ClInclude";
                texts.Add((Path.Combine(directory, name), isHeader ? NativeProjectItems.HeaderText(newline)
                    : NativeProjectItems.SourceText(NativeProjectItems.PrecompiledHeader(projectPath), newline)));
                break;
            case "NativeClass":
                if (AskNativeClass(project.Name, directory) is not { } asked)
                    return;
                var (header, source) = NativeProjectItems.ClassText(asked.Name, asked.Header, asked.Base, asked.VirtualDestructor,
                    asked.Source is null, NativeProjectItems.PrecompiledHeader(projectPath), newline);
                texts.Add((Path.Combine(directory, asked.Header), header));
                if (asked.Source is not null && source is not null)
                    texts.Add((Path.Combine(directory, asked.Source), source));
                break;
            default:
                return;
        }
        if (closing || !ReferenceEquals(activeSolution, solution) || solutionLoad is not null || projectOperation is not null || renaming)
            return;

        files.AddRange(texts.Select(text => text.Path));
        var written = new List<string>();
        List<string> added;
        renaming = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            foreach (var (path, text) in texts)
            {
                // CreateNew: never over a file that appeared since the name was checked.
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                written.Add(path);
                await stream.WriteAsync(NewFileEncoding.Bytes(text));
            }
            (var edits, added) = await Task.Run(() => NativeProjectItems.PrepareAsync(projectPath, files));
            ExplorerRemoval.Apply(edits);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EncoderFallbackException or InvalidDataException or System.Xml.XmlException)
        {
            // What was made for a project that then could not take it is taken away again.
            foreach (var path in written)
            {
                try { File.Delete(path); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            MessageBox.Show(this, error.Message, "Add", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            renaming = false;
            CommandManager.InvalidateRequerySuggested();
        }
        if (closing)
            return;

        if (added.Count > 0)
            await LoadSolutionAsync(solutionPath);
        foreach (var (path, _) in texts)
        {
            if (closing)
                return;
            await OpenEditorAsync(path, null);
        }
        var skipped = files.Count - added.Count;
        Status.Text = $"{project.Name} · 항목 {added.Count}개 추가" + (skipped > 0 ? $" · 이미 있는 항목 {skipped}개 제외" : "");
    }

    // Why a file of this name cannot be made in the directory; null when it can.
    private static string? NativeFileProblem(string directory, string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || name.EndsWith('.'))
            return "이름에 사용할 수 없는 문자가 있습니다.";
        var path = Path.Combine(directory, name);
        return File.Exists(path) || Directory.Exists(path) ? $"같은 이름의 항목이 이미 있습니다: {name}" : null;
    }

    // A dialog of labelled rows with a line for what is wrong and the two buttons.
    private (Window Dialog, TextBlock Problem, Button Accept) NativeDialog(string title, string acceptText, params UIElement[] rows)
    {
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MinHeight = 18 };
        problem.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");
        var accept = new Button { Content = acceptText, IsDefault = true, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button
        {
            Content = "취소", IsCancel = true, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        foreach (var row in rows)
            panel.Children.Add(row);
        panel.Children.Add(problem);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0), Children = { accept, cancel }
        });
        var dialog = new Window
        {
            Owner = this, Title = title, Width = 480, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, UseLayoutRounding = true, FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13,
            Content = panel
        };
        dialog.SetResourceReference(BackgroundProperty, "Brush202633");
        dialog.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        dialog.DpiChanged += (_, _) => dialog.InvalidateMeasure();
        accept.Click += (_, _) => dialog.DialogResult = true;
        return (dialog, problem, accept);
    }

    private static TextBlock NativeLabel(string text, bool first = false) =>
        new() { Text = text, Margin = new Thickness(0, first ? 0 : 12, 0, 6) };

    private static TextBox NativeBox(string name, string text = "")
    {
        var box = new TextBox { Padding = new Thickness(4), Text = text };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    // "New Item...": the kind of file and its name; null when the user cancels.
    private string? AskNativeItem(string projectName, string directory)
    {
        (string Label, string Stem, string Extension)[] kinds = [("C++ File (.cpp)", "Source", ".cpp"), ("Header File (.h)", "Header", ".h")];
        var kind = new ComboBox { ItemsSource = kinds.Select(entry => entry.Label).ToArray(), SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(kind, "항목 종류");
        var box = NativeBox("파일 이름", Free(kinds[0].Stem, kinds[0].Extension));
        var location = new TextBlock { Text = directory, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = directory, Opacity = 0.75 };
        var (dialog, problem, accept) = NativeDialog($"Add New Item - {projectName}", "추가",
            NativeLabel("항목 종류", first: true), kind, NativeLabel("파일 이름"), box, NativeLabel("위치"), location);

        // Until the user types a name, it follows the kind chosen.
        var typed = false;
        var setting = false;
        kind.SelectionChanged += (_, _) =>
        {
            var chosen = kinds[Math.Max(kind.SelectedIndex, 0)];
            setting = true;
            box.Text = typed && box.Text.Trim().Length > 0 ? Path.ChangeExtension(box.Text.Trim(), chosen.Extension) : Free(chosen.Stem, chosen.Extension);
            setting = false;
        };
        box.TextChanged += (_, _) =>
        {
            typed |= !setting;
            Check();
        };
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.Select(0, Path.GetFileNameWithoutExtension(box.Text).Length);
        };
        Check();
        return dialog.ShowDialog() == true ? FinalName() : null;

        string FinalName()
        {
            var name = box.Text.Trim();
            return name.Length == 0 || Path.HasExtension(name) ? name : name + kinds[Math.Max(kind.SelectedIndex, 0)].Extension;
        }

        void Check()
        {
            problem.Text = box.Text.Trim().Length == 0 ? "" : NativeFileProblem(directory, FinalName()) ?? "";
            accept.IsEnabled = box.Text.Trim().Length > 0 && problem.Text.Length == 0;
        }

        // "Source.cpp", or the first of "Source1.cpp", "Source2.cpp", … that is not there yet.
        string Free(string stem, string extension)
        {
            for (var number = 0; ; number++)
            {
                var name = stem + (number == 0 ? "" : number.ToString()) + extension;
                if (!File.Exists(Path.Combine(directory, name)))
                    return name;
            }
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex CppIdentifier();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(::[A-Za-z_][A-Za-z0-9_]*)*(<.*>)?$")]
    private static partial Regex CppTypeName();

    // "Class...": the name of the class, its files and what it is derived from. Source is null for
    // a class written inline, in the header alone.
    private (string Name, string Header, string? Source, string? Base, bool VirtualDestructor)? AskNativeClass(string projectName, string directory)
    {
        var name = NativeBox("Class name");
        var header = NativeBox(".h file");
        var source = NativeBox(".cpp file");
        var parent = NativeBox("Base class");
        var virtualDestructor = new CheckBox { Content = "Virtual destructor", Margin = new Thickness(0, 12, 0, 0) };
        var inline = new CheckBox { Content = "Inline", Margin = new Thickness(0, 8, 0, 0) };
        virtualDestructor.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        inline.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        var (dialog, problem, accept) = NativeDialog($"Add Class - {projectName}", "확인",
            NativeLabel("Class name", first: true), name, NativeLabel(".h file"), header, NativeLabel(".cpp file"), source,
            NativeLabel("Base class"), parent, virtualDestructor, inline);

        // The files are named after the class until the user names them.
        bool headerTyped = false, sourceTyped = false, setting = false;
        name.TextChanged += (_, _) =>
        {
            setting = true;
            if (!headerTyped)
                header.Text = name.Text.Trim().Length == 0 ? "" : name.Text.Trim() + ".h";
            if (!sourceTyped)
                source.Text = name.Text.Trim().Length == 0 ? "" : name.Text.Trim() + ".cpp";
            setting = false;
            Check();
        };
        header.TextChanged += (_, _) =>
        {
            headerTyped |= !setting;
            Check();
        };
        source.TextChanged += (_, _) =>
        {
            sourceTyped |= !setting;
            Check();
        };
        parent.TextChanged += (_, _) => Check();
        inline.Click += (_, _) =>
        {
            source.IsEnabled = inline.IsChecked != true;
            Check();
        };
        dialog.Loaded += (_, _) => name.Focus();
        Check();
        if (dialog.ShowDialog() != true)
            return null;
        return (name.Text.Trim(), header.Text.Trim(), inline.IsChecked == true ? null : source.Text.Trim(),
            parent.Text.Trim() is { Length: > 0 } derived ? derived : null, virtualDestructor.IsChecked == true);

        void Check()
        {
            var isInline = inline.IsChecked == true;
            var (className, headerName, sourceName, baseName) = (name.Text.Trim(), header.Text.Trim(), source.Text.Trim(), parent.Text.Trim());
            problem.Text = className.Length == 0 ? ""
                : !CppIdentifier().IsMatch(className) ? "클래스 이름으로 쓸 수 없는 이름입니다."
                : headerName.Length == 0 ? ".h 파일 이름을 입력하세요."
                : NativeFileProblem(directory, headerName) is { } wrongHeader ? wrongHeader
                : !isInline && sourceName.Length == 0 ? ".cpp 파일 이름을 입력하세요."
                : !isInline && NativeFileProblem(directory, sourceName) is { } wrongSource ? wrongSource
                : !isInline && sourceName.Equals(headerName, StringComparison.OrdinalIgnoreCase) ? ".h 파일과 .cpp 파일의 이름이 같습니다."
                : baseName.Length > 0 && !CppTypeName().IsMatch(baseName) ? "기본 클래스 이름이 올바르지 않습니다."
                : "";
            accept.IsEnabled = className.Length > 0 && problem.Text.Length == 0;
        }
    }
}
