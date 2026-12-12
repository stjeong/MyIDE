using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

// The line under an editor: where the caret is and what is selected at the left, and at the right
// what is known of the file: its length, line endings, encoding, language, and its size and time on disk.
internal static class EditorStatusBar
{
    public static Border Create(TextEditor editor, string path, Encoding encoding)
    {
        TextBlock Cell(string tip, double left = 18)
        {
            var cell = new TextBlock { Margin = new Thickness(left, 0, 0, 0), ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            cell.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
            return cell;
        }

        var position = Cell("커서 위치: 줄, 열", 0);
        var selection = Cell("선택한 글자 수와 줄 수");
        var disk = Cell("디스크에 저장된 파일의 크기와 수정 시각");
        var language = Cell("언어");
        var encodingCell = Cell("인코딩");
        var endings = Cell("줄 끝 문자");
        var length = Cell("문서의 줄 수와 글자 수");
        encodingCell.Text = Describe(encoding);
        language.Text = LanguageOf(path);
        // A C or C++ file says the standard its words are those of: that of its project, or the newest.
        if (CppEditorSupport.Of(editor) is { } cpp)
        {
            void Show() => language.Text = CppLanguage.NameOf(cpp.Standard);
            cpp.StandardChanged += Show;
            Show();
        }

        var panel = new DockPanel { LastChildFill = false };
        foreach (var cell in new[] { position, selection })
        {
            DockPanel.SetDock(cell, Dock.Left);
            panel.Children.Add(cell);
        }
        foreach (var cell in new[] { disk, language, encodingCell, endings, length })
        {
            DockPanel.SetDock(cell, Dock.Right);
            panel.Children.Add(cell);
        }
        var bar = new Border { Child = panel, Padding = new Thickness(10, 2, 10, 3) };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush252C39");
        System.Windows.Automation.AutomationProperties.SetName(bar, "편집기 상태");

        void ShowCaret()
        {
            var caret = editor.TextArea.Caret;
            position.Text = $"Ln {caret.Line}, Col {caret.Column}";
            var chosen = editor.TextArea.Selection;
            if (chosen.IsEmpty)
            {
                selection.Text = "";
                return;
            }
            var lines = chosen.EndPosition.Line - chosen.StartPosition.Line;
            selection.Text = $"선택 {chosen.Length:N0}자" + (lines != 0 ? $" · {Math.Abs(lines) + 1}줄" : "");
        }

        void ShowLength() => length.Text = $"{editor.Document.LineCount:N0}줄 · {editor.Document.TextLength:N0}자";

        // Read when the file is opened and each time it is saved, not at every key.
        void ShowFile()
        {
            endings.Text = EndingsOf(editor.Document.Text);
            try
            {
                var info = new FileInfo(path);
                disk.Text = info.Exists ? $"{Size(info.Length)} · {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}" : "저장되지 않음";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                disk.Text = "";
            }
        }

        editor.TextArea.Caret.PositionChanged += (_, _) => ShowCaret();
        editor.TextArea.SelectionChanged += (_, _) => ShowCaret();
        editor.Document.TextChanged += (_, _) => ShowLength();
        editor.Document.UndoStack.PropertyChanged += (_, e) =>
        {
            // The document is as the file is again: it was saved, or read anew.
            if (e.PropertyName == "IsOriginalFile" && editor.Document.UndoStack.IsOriginalFile)
                ShowFile();
        };
        ShowCaret();
        ShowLength();
        ShowFile();
        return bar;
    }

    private static string Describe(Encoding encoding)
    {
        var bom = encoding.GetPreamble().Length > 0;
        return encoding.CodePage switch
        {
            65001 => bom ? "UTF-8 BOM" : "UTF-8",
            1200 => "UTF-16 LE",
            1201 => "UTF-16 BE",
            12000 => "UTF-32 LE",
            12001 => "UTF-32 BE",
            _ => $"{encoding.WebName.ToUpperInvariant()} ({encoding.CodePage})"
        };
    }

    private static string EndingsOf(string text)
    {
        int both = 0, feed = 0, back = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\r')
            {
                if (index + 1 < text.Length && text[index + 1] == '\n')
                {
                    both++;
                    index++;
                }
                else
                {
                    back++;
                }
            }
            else if (text[index] == '\n')
            {
                feed++;
            }
        }
        var kinds = (both > 0 ? 1 : 0) + (feed > 0 ? 1 : 0) + (back > 0 ? 1 : 0);
        return kinds > 1 ? "줄 끝 혼합" : feed > 0 ? "LF" : back > 0 ? "CR" : "CRLF";
    }

    private static string Size(long bytes) =>
        bytes < 1024 ? $"{bytes:N0} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:N1} KB" : $"{bytes / (1024.0 * 1024):N1} MB";

    private static string LanguageOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "C#", ".py" or ".pyw" => "Python", ".go" => "Go", ".xaml" => "XAML", ".xml" or ".csproj" or ".props" or ".targets" or ".config" => "XML",
        ".json" => "JSON", ".md" => "Markdown", ".js" => "JavaScript", ".ts" => "TypeScript", ".html" or ".htm" => "HTML", ".css" => "CSS",
        ".yml" or ".yaml" => "YAML", ".sln" => "Solution", ".txt" => "Text", ".cpp" or ".cc" or ".h" or ".hpp" or ".c" => "C/C++",
        ".ps1" => "PowerShell", ".bat" or ".cmd" => "Batch", ".sql" => "SQL", ".mod" => "Go module",
        ".rgs" => "Registry script", ".idl" or ".odl" => "IDL", ".def" => "Module definition", ".vcxproj" or ".filters" => "XML",
        "" => "Text",
        var other => other.TrimStart('.').ToUpperInvariant()
    };
}
