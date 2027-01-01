using System.IO;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

// What "설정 > 편집" keeps for one language.
// WrapGlyphs: "Show visual glyphs for word wrap"; when absent it is as WordWrap is.
public sealed record LanguageSettings(int TabSize = 4, bool InsertSpaces = true, bool WordWrap = false, bool? WrapGlyphs = null)
{
    public bool ShowsWrapGlyphs => WordWrap && (WrapGlyphs ?? true);
}

// The languages the editor settings are kept for, and the options of the editors of each. The
// editors of a language share one set of options, so a change reaches those that are open too.
internal static class EditorLanguages
{
    public const string PlainText = "Plain Text";
    public const int MaxTabSize = 16;
    public const int MaxPadding = 100;

    // In the order of the tabs in the settings. Plain Text is every file that is none of the others.
    public static readonly IReadOnlyList<string> Names = ["C#", "C/C++", "JSON", "Python", "Go", PlainText];

    private static readonly Dictionary<string, TextEditorOptions> Options =
        Names.ToDictionary(name => name, _ => new TextEditorOptions { ConvertTabsToSpaces = true, AllowScrollBelowDocument = true });
    private static Dictionary<string, LanguageSettings> current = Names.ToDictionary(name => name, Default);

    public static LanguageSettings Default(string name) => new(WordWrap: name == PlainText);

    public static string Of(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return PlainText;
        if (CppLanguage.Handles(path))
            return "C/C++";
        if (PythonEditorSupport.Handles(path))
            return "Python";
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" => "C#", ".json" => "JSON", ".go" => "Go",
            _ => PlainText
        };
    }

    // The settings of every language. Those saved before there were languages had one tab size and
    // one choice of spaces for all files: these are taken over for each language.
    public static Dictionary<string, LanguageSettings> Resolve(AppSettings settings) => Names.ToDictionary(name => name, name =>
    {
        var one = settings.Languages is null
            ? Default(name) with { TabSize = settings.TabSize, InsertSpaces = settings.InsertSpaces }
            : settings.Languages.GetValueOrDefault(name) ?? Default(name);
        return one with { TabSize = Math.Clamp(one.TabSize, 1, MaxTabSize) };
    });

    public static void Apply(AppSettings settings)
    {
        current = Resolve(settings);
        foreach (var (name, one) in current)
        {
            Options[name].IndentationSize = one.TabSize;
            Options[name].ConvertTabsToSpaces = one.InsertSpaces;
        }
        leftPadding = Math.Clamp(settings.EditorPaddingLeft, 0, MaxPadding);
        rightPadding = Math.Clamp(settings.EditorPaddingRight, 0, MaxPadding);
        // Word wrap and the padding are of each editor: those that are open get them anew.
        foreach (var (editor, kind) in Editors)
        {
            if (kind.Wraps)
                ApplyWordWrap(editor, kind.Path);
            else
                SetPadding(editor);
        }
    }

    // The editors there are, and for each whether it follows the word wrap of the language of its file.
    private sealed record Kind(string? Path, bool Wraps);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextEditor, Kind> Editors = [];

    public static TextEditorOptions OptionsOf(string? path) => Options[Of(path)];

    // The space between the text and what is beside it: the line numbers and the edge of the view.
    private static double leftPadding = 6, rightPadding = 6;
    // More on the right when the glyphs of wrapped lines are drawn there.
    private const double GlyphWidth = 12;

    // Without word wrap: what the panes of a comparison and of a dump have.
    public static void SetPadding(TextEditor editor)
    {
        Editors.AddOrUpdate(editor, new Kind(null, false));
        SetWordWrap(editor, false, false);
    }

    // The word wrap of the language of the file, with its glyphs.
    public static void ApplyWordWrap(TextEditor editor, string? path)
    {
        Editors.AddOrUpdate(editor, new Kind(path, true));
        SetWordWrap(editor, current[Of(path)].WordWrap, current[Of(path)].ShowsWrapGlyphs);
    }

    // The horizontal scroll bar is set on the editor itself, so it is taken away here: with it the
    // lines would not be wrapped at the edge of the view.
    private static void SetWordWrap(TextEditor editor, bool wrap, bool glyphs)
    {
        editor.WordWrap = wrap;
        editor.HorizontalScrollBarVisibility = wrap
            ? System.Windows.Controls.ScrollBarVisibility.Disabled : System.Windows.Controls.ScrollBarVisibility.Auto;

        var view = editor.TextArea.TextView;
        glyphs &= wrap;
        view.Margin = new System.Windows.Thickness(leftPadding, 0, rightPadding + (glyphs ? GlyphWidth : 0), 0);
        // The glyphs are drawn in the margin, beyond the view. Nothing else gets there: wrapped
        // lines end at the edge of the view and there is no scrolling sideways.
        if (glyphs)
            view.ClipToBounds = false;
        else
            view.ClearValue(System.Windows.UIElement.ClipToBoundsProperty);
        var renderer = view.BackgroundRenderers.OfType<WrapGlyphs>().FirstOrDefault();
        if (glyphs && renderer is null)
            view.BackgroundRenderers.Add(new WrapGlyphs());
        else if (!glyphs && renderer is not null)
            view.BackgroundRenderers.Remove(renderer);
    }

    // An arrow that turns back, right of every line of the view that goes on in the next one.
    private sealed class WrapGlyphs : ICSharpCode.AvalonEdit.Rendering.IBackgroundRenderer
    {
        public ICSharpCode.AvalonEdit.Rendering.KnownLayer Layer => ICSharpCode.AvalonEdit.Rendering.KnownLayer.Background;

        public void Draw(ICSharpCode.AvalonEdit.Rendering.TextView textView, System.Windows.Media.DrawingContext drawingContext)
        {
            if (!textView.VisualLinesValid)
                return;
            var brush = textView.TryFindResource("Brush9EAEC2") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
            var pen = new System.Windows.Media.Pen(brush, 1.2);
            pen.Freeze();
            var left = textView.ActualWidth + 3;
            foreach (var line in textView.VisualLines)
            {
                var lines = line.TextLines;
                for (var index = 0; index < lines.Count - 1; index++)
                {
                    var top = line.GetTextLineVisualYPosition(lines[index], ICSharpCode.AvalonEdit.Rendering.VisualYPosition.TextTop) - textView.VerticalOffset;
                    var bottom = line.GetTextLineVisualYPosition(lines[index], ICSharpCode.AvalonEdit.Rendering.VisualYPosition.TextBottom) - textView.VerticalOffset;
                    var height = bottom - top;
                    // Down the right side, then back to the left with an arrow head.
                    var (right, low) = (left + 8, top + height * 0.68);
                    var geometry = new System.Windows.Media.StreamGeometry();
                    using (var context = geometry.Open())
                    {
                        context.BeginFigure(new System.Windows.Point(right, top + height * 0.28), false, false);
                        context.LineTo(new System.Windows.Point(right, low), true, true);
                        context.LineTo(new System.Windows.Point(left, low), true, true);
                        context.BeginFigure(new System.Windows.Point(left + 3, low - 3), false, false);
                        context.LineTo(new System.Windows.Point(left, low), true, true);
                        context.LineTo(new System.Windows.Point(left + 3, low + 3), true, true);
                    }
                    geometry.Freeze();
                    drawingContext.DrawGeometry(null, pen, geometry);
                }
            }
        }
    }
}
