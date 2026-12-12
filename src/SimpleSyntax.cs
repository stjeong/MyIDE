using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// Syntax colors for the small languages beside C++ in a Visual Studio project: registry scripts
// (.rgs), interface definitions (.idl) and module definitions (.def).
internal sealed class SimpleSyntax : DocumentColorizingTransformer
{
    private enum Kind { Comment, String, Number, Keyword, Attribute, Directive }

    private sealed record Rules(string[] LineComments, bool BlockComments, string Quotes, bool Directives, bool IgnoreCase,
        HashSet<string> Keywords, HashSet<string> Attributes, bool Registry);

    private static HashSet<string> Words(bool ignoreCase, string words) =>
        new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // A registry script of ATL: root keys, what is done with a key, and the type before a value.
    private static readonly Rules Rgs = new([], false, "'", false, true,
        Words(true, "HKCR HKCU HKLM HKU HKPD HKDD HKCC HKEY_CLASSES_ROOT HKEY_CURRENT_USER HKEY_LOCAL_MACHINE HKEY_USERS " +
                    "HKEY_PERFORMANCE_DATA HKEY_DYN_DATA HKEY_CURRENT_CONFIG NoRemove ForceRemove Delete val"),
        [], Registry: true);

    private static readonly Rules Idl = new(["//"], true, "\"'", true, false,
        Words(false, "import importlib interface dispinterface coclass library module typedef struct union enum const cpp_quote " +
                     "midl_pragma properties methods switch case default void boolean byte char wchar_t short int long hyper float " +
                     "double small unsigned signed handle_t error_status_t __int64 __int3264 __int32 __int8 __int16 pipe sizeof " +
                     "TRUE FALSE NULL declare_guid runtimeclass delegate namespace requires apicontract attribute event static " +
                     "HRESULT BSTR VARIANT VARIANT_BOOL SAFEARRAY IUnknown IDispatch GUID REFIID LPCOLESTR LPOLESTR LPWSTR LPCWSTR " +
                     "LPSTR LPCSTR DWORD WORD BYTE LONG ULONG SHORT USHORT INT UINT BOOL DATE CURRENCY SCODE DISPID LCID"),
        Words(false, "uuid object dual oleautomation pointer_default unique ref ptr in out retval id propget propput propputref " +
                     "helpstring helpcontext helpfile helpstringcontext helpstringdll version default source restricted hidden " +
                     "nonextensible local size_is length_is max_is min_is first_is last_is string iid_is defaultvalue optional " +
                     "lcid vararg switch_is switch_type appobject control aggregatable noncreatable licensed async_uuid entry " +
                     "dllname public v1_enum range callback call_as annotation custom readonly bindable requestedit displaybind " +
                     "defaultbind immediatebind uidefault usesgetlasterror replaceable nonbrowsable defaultcollelem defaultvtable " +
                     "byte_count context_handle handle transmit_as represent_as wire_marshal user_marshal idempotent broadcast " +
                     "maybe message endpoint implicit_handle explicit_handle auto_handle comm_status fault_status ms_union " +
                     "allocate code nocode notify encode decode partial_ignore ignore odl proxy oleautomation exclusiveto " +
                     "marshaling_behavior threading activatable contract overload eventadd eventremove"),
        Registry: false);

    // A module definition for the linker: statements and what follows an exported name.
    private static readonly Rules Def = new([";"], false, "\"", false, true,
        Words(true, "LIBRARY NAME EXPORTS HEAPSIZE STACKSIZE STUB SECTIONS SEGMENTS VERSION DESCRIPTION BASE PRIVATE NONAME DATA " +
                    "CONSTANT READ WRITE EXECUTE SHARED EXETYPE CODE IMPORTS FUNCTIONS INCLUDE"),
        [], Registry: false);

    private static readonly Regex Guid = new(@"\{?[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}?");
    private static readonly Regex Replaceable = new(@"%\w+%");
    private readonly Rules rules;
    private readonly List<(int Start, int End, Kind Kind)> spans = [];
    private ITextSourceVersion? version;

    private SimpleSyntax(Rules rules) => this.rules = rules;

    private static Rules? RulesOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".rgs" => Rgs, ".idl" or ".odl" or ".acf" => Idl, ".def" => Def, _ => null
    };

    public static bool Handles(string path) => RulesOf(path) is not null;

    public static void Attach(TextEditor editor, string path)
    {
        if (RulesOf(path) is { } rules)
            editor.TextArea.TextView.LineTransformers.Add(new SimpleSyntax(rules));
    }

    private void Read(string text)
    {
        spans.Clear();
        var index = 0;
        var brackets = 0;
        var lineStart = true;
        while (index < text.Length)
        {
            var character = text[index];
            var start = index;
            if (character == '\n')
            {
                lineStart = true;
                index++;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }
            var first = lineStart;
            lineStart = false;
            if (rules.LineComments.FirstOrDefault(mark => string.CompareOrdinal(text, index, mark, 0, mark.Length) == 0) is not null)
            {
                while (index < text.Length && text[index] != '\n')
                    index++;
                spans.Add((start, index, Kind.Comment));
            }
            else if (rules.BlockComments && character == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? text.Length : end + 2;
                spans.Add((start, index, Kind.Comment));
            }
            else if (rules.Directives && character == '#' && first)
            {
                index++;
                while (index < text.Length && (char.IsLetter(text[index]) || text[index] is ' ' or '\t' && index == start + 1))
                    index++;
                spans.Add((start, index, Kind.Directive));
            }
            else if (rules.Quotes.Contains(character))
            {
                index++;
                // In a registry script a quote inside a string is written twice.
                while (index < text.Length && text[index] != '\n')
                {
                    if (text[index] == character)
                    {
                        if (rules.Registry && index + 1 < text.Length && text[index + 1] == character)
                        {
                            index += 2;
                            continue;
                        }
                        break;
                    }
                    index += !rules.Registry && text[index] == '\\' && index + 1 < text.Length ? 2 : 1;
                }
                if (index < text.Length && text[index] == character)
                    index++;
                spans.Add((start, Math.Min(index, text.Length), Kind.String));
            }
            else if (char.IsDigit(character))
            {
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '.'))
                    index++;
                // Part of a GUID is no number of its own; the whole is colored as one below.
                if (!(index < text.Length && text[index] == '-') && !(start > 0 && text[start - 1] is '-' or '{'))
                    spans.Add((start, index, Kind.Number));
            }
            else if (char.IsLetter(character) || character == '_')
            {
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                    index++;
                var word = text[start..index];
                if (brackets > 0 && rules.Attributes.Contains(word))
                    spans.Add((start, index, Kind.Attribute));
                else if (rules.Keywords.Contains(word))
                    spans.Add((start, index, Kind.Keyword));
                else if (rules.Registry && word.Length == 1 && "sdmbSDMB".Contains(word[0]) && AfterEquals(text, start))
                    spans.Add((start, index, Kind.Keyword));
            }
            else
            {
                if (character == '[')
                    brackets++;
                else if (character == ']' && brackets > 0)
                    brackets--;
                index++;
            }
        }
    }

    // val Name = s 'text': the letter after the equals sign says what kind of value follows.
    private static bool AfterEquals(string text, int index)
    {
        for (index--; index >= 0 && text[index] is ' ' or '\t'; index--)
        {
        }
        return index >= 0 && text[index] == '=';
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        var document = CurrentContext.Document;
        if (version is null || version.CompareAge(document.Version) != 0)
        {
            version = document.Version;
            Read(document.Text);
        }
        int low = 0, high = spans.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (spans[middle].End <= line.Offset)
                low = middle + 1;
            else
                high = middle;
        }
        for (var index = low; index < spans.Count && spans[index].Start < line.EndOffset; index++)
        {
            var brush = spans[index].Kind switch
            {
                Kind.String => Theme.String,
                Kind.Number => Theme.Number,
                Kind.Comment => Theme.Comment,
                Kind.Directive => Theme.Directive,
                Kind.Attribute => Theme.AttributeName,
                _ => Theme.Keyword
            };
            Apply(spans[index].Start, spans[index].End, line, brush);
        }
        var text = document.GetText(line);
        foreach (Match guid in Guid.Matches(text))
        {
            if (!InComment(line.Offset + guid.Index))
                Apply(line.Offset + guid.Index, line.Offset + guid.Index + guid.Length, line, Theme.Number);
        }
        if (rules.Registry)
        {
            // %MODULE% and the like, which the registrar replaces; inside a string too.
            foreach (Match name in Replaceable.Matches(text))
                Apply(line.Offset + name.Index, line.Offset + name.Index + name.Length, line, Theme.Directive);
        }
    }

    private bool InComment(int offset) => spans.Any(span => span.Kind == Kind.Comment && span.Start <= offset && offset < span.End);

    private void Apply(int start, int end, DocumentLine line, Brush brush)
    {
        start = Math.Max(start, line.Offset);
        end = Math.Min(end, line.EndOffset);
        if (start < end)
            ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
    }
}
