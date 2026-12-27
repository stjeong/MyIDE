using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MyIDE;

// A property of a project file as the "Properties" window shows it. Choices: what it can be, when
// that is a short list; "" in it stands for "not said in the project".
// Toolsets: the Visual C++ toolset, chosen among those installed on this computer.
internal sealed record ProjectProperty(string Name, string Label, string[]? Choices, string Value, string Hint = "", bool Toolsets = false);

// The text of a project file as it was read, and how it is written back.
internal sealed record ProjectText(string Text, Encoding Encoding, bool Mark);

// Reads the general properties of a .csproj or .vcxproj from its XML and writes the changed ones
// back, leaving the rest of the file as it is. A configuration (the project's own, as
// Debug|AnyCPU) picks the conditioned groups that apply: what they say wins over the rest, and
// what is said for each configuration is written to them alone.
internal static class ProjectProperties
{
    // Where a property stands in the file.
    private enum Place
    {
        Property,           // any <PropertyGroup> without a condition (.csproj)
        Globals,            // <PropertyGroup Label="Globals"> (.vcxproj)
        Configuration,      // each <PropertyGroup Label="Configuration">
        Compile,            // <ClCompile> of each <ItemDefinitionGroup>
        Link                // <Link> of each <ItemDefinitionGroup>
    }

    // PerConfiguration: a property of a .csproj that is said for the configuration chosen, in a
    // <PropertyGroup> whose condition names it, as Visual Studio does.
    private sealed record Field(string Name, string Label, Place Place, string[]? Choices = null, string Hint = "",
        bool PerConfiguration = false, bool Toolsets = false);

    private static readonly Field[] CSharp =
    [
        new("OutputType", "Output type", Place.Property, ["", "Exe", "WinExe", "Library"]),
        new("TargetFramework", "Target framework", Place.Property, null, "예: net10.0, net10.0-windows, net48"),
        new("TargetFrameworks", "Target frameworks", Place.Property, null, "여러 개일 때 ;로 구분"),
        new("AssemblyName", "Assembly name", Place.Property),
        new("RootNamespace", "Default namespace", Place.Property),
        new("Version", "Version", Place.Property),
        new("LangVersion", "Language version", Place.Property, null, "예: latest, preview, 12.0"),
        new("Nullable", "Nullable", Place.Property, ["", "enable", "disable", "warnings", "annotations"]),
        new("ImplicitUsings", "Implicit usings", Place.Property, ["", "enable", "disable"]),
        new("PlatformTarget", "Platform target", Place.Property, ["", "AnyCPU", "x86", "x64", "ARM64"]),
        new("AllowUnsafeBlocks", "Allow unsafe code", Place.Property, ["", "true", "false"]),
        new("TreatWarningsAsErrors", "Warnings as errors", Place.Property, ["", "true", "false"]),
        new("DefineConstants", "Conditional compilation symbols", Place.Property, null,
            "선택한 구성에만 씁니다. ;로 구분 (예: $(DefineConstants);MY_SYMBOL)", PerConfiguration: true),
        new("Optimize", "Optimize code", Place.Property, ["", "true", "false"], PerConfiguration: true),
        new("DebugType", "Debug symbols", Place.Property, ["", "portable", "embedded", "full", "pdbonly", "none"], PerConfiguration: true)
    ];

    private static readonly Field[] Native =
    [
        new("ConfigurationType", "Configuration type", Place.Configuration, ["", "Application", "DynamicLibrary", "StaticLibrary", "Utility", "Makefile"]),
        new("PlatformToolset", "Platform toolset", Place.Configuration, null, "예: v143, v145", Toolsets: true),
        new("CharacterSet", "Character set", Place.Configuration, ["", "Unicode", "MultiByte", "NotSet"]),
        new("WindowsTargetPlatformVersion", "Windows SDK version", Place.Globals, null, "예: 10.0"),
        new("RootNamespace", "Root namespace", Place.Globals),
        new("LanguageStandard", "C++ language standard", Place.Compile, ["", "Default", "stdcpp14", "stdcpp17", "stdcpp20", "stdcpp23", "stdcpplatest"]),
        new("LanguageStandard_C", "C language standard", Place.Compile, ["", "Default", "stdc11", "stdc17", "stdclatest"]),
        new("WarningLevel", "Warning level", Place.Compile, ["", "TurnOffAllWarnings", "Level1", "Level2", "Level3", "Level4", "EnableAllWarnings"]),
        new("AdditionalIncludeDirectories", "Additional include directories", Place.Compile, null, ";로 구분"),
        new("PreprocessorDefinitions", "Preprocessor definitions", Place.Compile, null, ";로 구분"),
        new("SubSystem", "Subsystem", Place.Link, ["", "Console", "Windows", "Native"]),
        new("AdditionalDependencies", "Additional dependencies", Place.Link, null, ";로 구분")
    ];

    // A C++ project for Linux says its standard to gcc.
    private static readonly Field[] Linux =
    [
        new("ConfigurationType", "Configuration type", Place.Configuration, ["", "Application", "DynamicLibrary", "StaticLibrary", "Makefile"]),
        new("PlatformToolset", "Platform toolset", Place.Configuration, null, "예: WSL2_1_0, Remote_GCC_1_0"),
        new("RootNamespace", "Root namespace", Place.Globals),
        new("CppLanguageStandard", "C++ language standard", Place.Compile, ["", "c++11", "c++14", "c++17", "c++20", "c++23", "c++2b", "gnu++17", "gnu++20"]),
        new("CLanguageStandard", "C language standard", Place.Compile, ["", "c89", "c99", "c11", "gnu99", "gnu11"]),
        new("AdditionalIncludeDirectories", "Additional include directories", Place.Compile, null, ";로 구분"),
        new("PreprocessorDefinitions", "Preprocessor definitions", Place.Compile, null, ";로 구분")
    ];

    public static bool Handles(string path) =>
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase);

    // The condition of a <PropertyGroup> written for one configuration.
    private static string ConditionOf(BuildConfiguration configuration) =>
        $"'$(Configuration)|$(Platform)'=='{configuration.Name}|{configuration.Platform}'";

    private static Field[] FieldsOf(string path, XElement root)
    {
        if (!path.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase))
            return CSharp;
        return root.Descendants(root.Name.Namespace + "ApplicationType").Any(type => type.Value.Trim() == "Linux") ? Linux : Native;
    }

    private static string? LabelOf(XElement element) => element.Attribute("Label")?.Value;

    private static bool Conditioned(XElement element) => element.Attribute("Condition") is not null;

    // Whether a group applies to the configuration: without a condition it applies to all; null:
    // no configuration is chosen, and every group of the kind counts, as before there were any.
    private static bool AppliesTo(XElement group, BuildConfiguration? configuration) =>
        configuration is null || !Conditioned(group) || ConfigurationCondition.Holds(group.Attribute("Condition")!.Value, configuration);

    // The conditioned <PropertyGroup>s that hold for the configuration.
    private static List<XElement> ForConfiguration(XElement root, BuildConfiguration? configuration) =>
        configuration is null ? [] : root.Elements(root.Name.Namespace + "PropertyGroup")
            .Where(group => Conditioned(group) && LabelOf(group) is null && AppliesTo(group, configuration)).ToList();

    // The elements a property of the place is written in; those that exist.
    private static IEnumerable<XElement> Parents(XElement root, Place place, BuildConfiguration? configuration)
    {
        var space = root.Name.Namespace;
        switch (place)
        {
            case Place.Property:
                return root.Elements(space + "PropertyGroup").Where(group => !Conditioned(group));
            case Place.Globals:
                return root.Elements(space + "PropertyGroup").Where(group => LabelOf(group) == "Globals");
            case Place.Configuration:
                return root.Elements(space + "PropertyGroup")
                    .Where(group => LabelOf(group) == "Configuration" && AppliesTo(group, configuration));
            default:
                return root.Elements(space + "ItemDefinitionGroup").Where(group => AppliesTo(group, configuration))
                    .SelectMany(group => group.Elements(space + (place == Place.Compile ? "ClCompile" : "Link")));
        }
    }

    // The text of the file, as it is to be written back.
    public static ProjectText Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var encoding = reader.CurrentEncoding;
        var mark = encoding.GetPreamble() is { Length: > 0 } preamble && bytes.AsSpan().StartsWith(preamble);
        Parse(text);
        return new ProjectText(text, encoding, mark);
    }

    // The properties as the configuration sees them in the text of the project file.
    public static List<ProjectProperty> Read(string path, string text, BuildConfiguration? configuration)
    {
        var root = Parse(text);
        var space = root.Name.Namespace;
        var result = new List<ProjectProperty>();
        var own = ForConfiguration(root, configuration);
        foreach (var field in FieldsOf(path, root))
        {
            string value;
            if (field.Place == Place.Property)
            {
                // As MSBuild reads it: the last that says it, of the groups that apply.
                value = root.Elements(space + "PropertyGroup").Where(group => !Conditioned(group) || own.Contains(group))
                    .Select(group => group.Element(space + field.Name)?.Value.Trim()).LastOrDefault(found => found is not null) ?? "";
            }
            else
            {
                // Of several configurations the first that says it; they mostly say the same.
                value = Parents(root, field.Place, configuration).Select(parent => parent.Element(space + field.Name)?.Value.Trim())
                    .FirstOrDefault(found => found is not null) ?? "";
            }
            // One of "TargetFramework" and "TargetFrameworks" is said; the other is not offered.
            if (value.Length == 0 && field.Name is "TargetFrameworks")
                continue;
            if (field.Name is "TargetFramework" && value.Length == 0 &&
                Parents(root, Place.Property, null).Any(parent => parent.Element(space + "TargetFrameworks") is not null))
                continue;
            var choices = field.Choices is { } list && !list.Contains(value, StringComparer.OrdinalIgnoreCase) ? [.. list, value] : field.Choices;
            result.Add(new ProjectProperty(field.Name, field.Label, choices, value, field.Hint, field.Toolsets));
        }
        return result;
    }

    // Gives the text with the properties given, by name, written for the configuration; "" takes a
    // property out. Only the places that change are touched: layout and comments stay.
    public static string Apply(string path, string text, BuildConfiguration? configuration, IReadOnlyDictionary<string, string> changed)
    {
        if (changed.Count == 0)
            return text;
        foreach (var field in FieldsOf(path, Parse(text)))
        {
            if (!changed.TryGetValue(field.Name, out var value))
                continue;
            // One change at a time, each found in the text as it is by then.
            for (var round = 0; round < 500; round++)
            {
                var next = Step(text, field, value.Trim(), configuration);
                if (next is null)
                    break;
                text = next;
            }
        }
        Parse(text);    // what is written is still a project file
        return text;
    }

    // Writes the text to the file when it is not what was read, in the encoding it was read in.
    public static bool Write(string path, ProjectText read, string text)
    {
        if (text == read.Text)
            return false;
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, text, read.Encoding is UTF8Encoding ? new UTF8Encoding(read.Mark) : read.Encoding);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return true;
    }

    private static XElement Parse(string text) =>
        XDocument.Parse(text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace).Root
        ?? throw new InvalidDataException("프로젝트 파일에 루트 요소가 없습니다.");

    // Does the next change the property still needs and gives the text after it; null when none is left.
    private static string? Step(string text, Field field, string value, BuildConfiguration? configuration)
    {
        var root = Parse(text);
        var space = root.Name.Namespace;
        var parents = Parents(root, field.Place, configuration).ToList();
        if (field.Place == Place.Property)
        {
            // The groups of the configuration that say it win over the rest: they are changed.
            var own = ForConfiguration(root, configuration);
            var overriding = own.Select(group => group.Element(space + field.Name)).OfType<XElement>().ToList();
            foreach (var element in overriding)
            {
                if (value.Length == 0)
                    return Remove(text, element);
                if (element.Value.Trim() != value || element.HasElements)
                    return SetValue(text, element, value);
            }
            if (overriding.Count > 0 && value.Length > 0)
                return null;
            if (field.PerConfiguration && configuration is not null)
            {
                // Said for the configuration alone, in its group; one is made when it has none.
                if (value.Length == 0)
                    return null;
                if (own.FirstOrDefault() is { } group)
                    return AddChild(text, group, field.Name, value);
                var groups = root.Elements(space + "PropertyGroup").ToList();
                var after = groups.LastOrDefault()?.ElementsAfterSelf().FirstOrDefault();
                return AddChild(text, root, "PropertyGroup", null, before: after ?? root.Elements().FirstOrDefault(element => groups.Count == 0),
                    condition: ConditionOf(configuration));
            }
            // Where it is said now; else in the first group, which is where such things stand.
            var saying = parents.Where(parent => parent.Element(space + field.Name) is not null).ToList();
            parents = saying.Count > 0 ? saying : [.. parents.Take(1)];
            if (parents.Count == 0)
                return value.Length == 0 ? null : AddChild(text, root, "PropertyGroup", null);
        }
        else if (field.Place is Place.Compile or Place.Link && value.Length > 0)
        {
            // Every configuration chosen gets it: a group without the tool is given one.
            var tool = field.Place == Place.Compile ? "ClCompile" : "Link";
            var groups = root.Elements(space + "ItemDefinitionGroup").Where(group => AppliesTo(group, configuration)).ToList();
            if (groups.Count == 0)
                return AddChild(text, root, "ItemDefinitionGroup", null, before: root.Elements(space + "Import").LastOrDefault(),
                    condition: configuration is null ? null : ConditionOf(configuration));
            if (groups.FirstOrDefault(group => group.Element(space + tool) is null) is { } without)
                return AddChild(text, without, tool, null);
        }
        foreach (var parent in parents)
        {
            var element = parent.Element(space + field.Name);
            if (element is null)
            {
                if (value.Length > 0)
                    return AddChild(text, parent, field.Name, value);
            }
            else if (value.Length == 0)
                return Remove(text, element);
            else if (element.Value.Trim() != value || element.HasElements)
                return SetValue(text, element, value);
        }
        return null;
    }

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string LineEnd(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    // Where the "<" of the element is in the text: the reader counts lines and columns from 1.
    private static int StartOf(string text, XElement element)
    {
        var info = (IXmlLineInfo)element;
        var (line, offset) = (1, 0);
        while (line < info.LineNumber)
        {
            var end = text.IndexOfAny(['\r', '\n'], offset);
            if (end < 0)
                throw new InvalidDataException("프로젝트 파일에서 요소의 위치를 찾을 수 없습니다.");
            offset = text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? end + 2 : end + 1;
            line++;
        }
        var start = offset + info.LinePosition - 2;
        if (start < 0 || start >= text.Length || text[start] != '<')
            throw new InvalidDataException("프로젝트 파일에서 요소의 위치를 찾을 수 없습니다.");
        return start;
    }

    // The ">" that ends the tag beginning at the offset; a ">" inside a quoted value is none.
    private static int TagEnd(string text, int start)
    {
        var quote = '\0';
        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == quote)
                    quote = '\0';
            }
            else if (character is '"' or '\'')
                quote = character;
            else if (character == '>')
                return index;
        }
        throw new InvalidDataException("프로젝트 파일의 태그가 끝나지 않습니다.");
    }

    // The parts of an element in the text: its "<", the ">" of its start tag, and, unless it is
    // written as <a/>, the "<" and the ">" of its end tag.
    private static (int Start, int OpenEnd, int CloseStart, int End, bool Empty) Span(string text, XElement element)
    {
        var start = StartOf(text, element);
        var openEnd = TagEnd(text, start);
        if (text[openEnd - 1] == '/')
            return (start, openEnd, openEnd, openEnd, true);
        var name = text[(start + 1)..openEnd].Split([' ', '\t', '\r', '\n'], 2)[0];
        var depth = 1;
        var index = openEnd + 1;
        while (index < text.Length)
        {
            var next = text.IndexOf('<', index);
            if (next < 0)
                break;
            if (string.CompareOrdinal(text, next, "<!--", 0, 4) == 0)
            {
                index = text.IndexOf("-->", next + 4, StringComparison.Ordinal) is var end and >= 0 ? end + 3 : text.Length;
                continue;
            }
            if (string.CompareOrdinal(text, next, "<![CDATA[", 0, 9) == 0)
            {
                index = text.IndexOf("]]>", next + 9, StringComparison.Ordinal) is var end and >= 0 ? end + 3 : text.Length;
                continue;
            }
            var tagEnd = TagEnd(text, next);
            var closing = text[next + 1] == '/';
            var tag = text[(next + (closing ? 2 : 1))..tagEnd].TrimEnd('/').Split([' ', '\t', '\r', '\n'], 2)[0];
            if (tag == name)
            {
                if (closing)
                {
                    if (--depth == 0)
                        return (start, openEnd, next, tagEnd, false);
                }
                else if (text[tagEnd - 1] != '/')
                    depth++;
            }
            index = tagEnd + 1;
        }
        throw new InvalidDataException($"프로젝트 파일에서 </{name}>을 찾을 수 없습니다.");
    }

    // The blanks the line of the offset begins with, when nothing else stands before the offset.
    private static string IndentAt(string text, int offset)
    {
        var line = text.LastIndexOfAny(['\r', '\n'], Math.Max(0, offset - 1)) + 1;
        var lead = text[line..offset];
        return string.IsNullOrWhiteSpace(lead) ? lead : "";
    }

    private static string SetValue(string text, XElement element, string value)
    {
        var span = Span(text, element);
        if (span.Empty)
        {
            var name = element.Name.LocalName;
            return text[..(span.OpenEnd - 1)].TrimEnd() + ">" + Escape(value) + $"</{name}>" + text[(span.End + 1)..];
        }
        return text[..(span.OpenEnd + 1)] + Escape(value) + text[span.CloseStart..];
    }

    // Takes the element out, with its line when it has one of its own.
    private static string Remove(string text, XElement element)
    {
        var span = Span(text, element);
        var (from, to) = (span.Start, span.End + 1);
        var indent = IndentAt(text, from);
        var alone = (indent.Length > 0 || from == 0 || text[from - 1] is '\r' or '\n') &&
                    (to >= text.Length || text[to] is '\r' or '\n');
        if (alone)
        {
            from -= indent.Length;
            if (to < text.Length && text[to] == '\r')
                to++;
            if (to < text.Length && text[to] == '\n')
                to++;
        }
        return text[..from] + text[to..];
    }

    // Adds <name>value</name> to the parent as its last element, or before one of its elements, on
    // a line of its own and indented as its siblings are. value null: an element to hold others,
    // with the condition given.
    private static string AddChild(string text, XElement parent, string name, string? value, XElement? before = null,
        string? condition = null)
    {
        var line = LineEnd(text);
        var span = Span(text, parent);
        var own = IndentAt(text, span.Start);
        var start = condition is null ? $"<{name}>" : $"<{name} Condition=\"{Escape(condition).Replace("\"", "&quot;")}\">";
        string Written(string indent) => value is null ? $"{start}{line}{indent}</{name}>" : $"<{name}>{Escape(value)}</{name}>";
        if (before is not null)
        {
            var at = StartOf(text, before);
            var indent = IndentAt(text, at);
            return text[..at] + Written(indent) + line + indent + text[at..];
        }
        if (parent.Elements().LastOrDefault() is { } last)
        {
            var lastSpan = Span(text, last);
            var indent = IndentAt(text, lastSpan.Start);
            // Siblings on one line with their parent: the new one follows them there.
            var lead = indent.Length > 0 || lastSpan.Start == 0 || text[lastSpan.Start - 1] is '\r' or '\n' ? line + indent : "";
            return text[..(lastSpan.End + 1)] + lead + Written(indent) + text[(lastSpan.End + 1)..];
        }
        var inner = own + "  ";
        if (span.Empty)
        {
            var parentName = text[(span.Start + 1)..(span.OpenEnd - 1)].Split([' ', '\t', '\r', '\n'], 2)[0];
            return text[..(span.OpenEnd - 1)].TrimEnd() + ">" + line + inner + Written(inner) + line + own + $"</{parentName}>" +
                   text[(span.End + 1)..];
        }
        // No element in it yet: what stands between its tags, blanks or a comment, stays before the new one.
        var between = text[(span.OpenEnd + 1)..span.CloseStart];
        var kept = between.TrimEnd();
        return text[..(span.OpenEnd + 1)] + kept + line + inner + Written(inner) + line + own + text[span.CloseStart..];
    }
}

// Whether a condition of a project file holds for a configuration. It knows $(Configuration) and
// $(Platform), quoted values compared with == and !=, "and", "or" and parentheses; a condition that
// says anything else does not hold, as it cannot be told without evaluating the project.
internal static class ConfigurationCondition
{
    public static bool Holds(string condition, BuildConfiguration configuration)
    {
        var text = condition.Replace("$(Configuration)", configuration.Name, StringComparison.OrdinalIgnoreCase)
            .Replace("$(Platform)", configuration.Platform, StringComparison.OrdinalIgnoreCase);
        if (text.Contains("$(", StringComparison.Ordinal) || text.Contains("@(", StringComparison.Ordinal) ||
            text.Contains("%(", StringComparison.Ordinal))
            return false;
        var index = 0;
        try
        {
            var result = Or(text, ref index);
            Blanks(text, ref index);
            return index == text.Length && result;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void Blanks(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
    }

    private static bool Word(string text, ref int index, string word)
    {
        Blanks(text, ref index);
        if (index + word.Length > text.Length || string.Compare(text, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) != 0)
            return false;
        var end = index + word.Length;
        if (char.IsLetterOrDigit(word[^1]) && end < text.Length && char.IsLetterOrDigit(text[end]))
            return false;
        index = end;
        return true;
    }

    private static bool Or(string text, ref int index)
    {
        var result = And(text, ref index);
        while (Word(text, ref index, "or"))
            result |= And(text, ref index);
        return result;
    }

    private static bool And(string text, ref int index)
    {
        var result = Comparison(text, ref index);
        while (Word(text, ref index, "and"))
            result &= Comparison(text, ref index);
        return result;
    }

    private static bool Comparison(string text, ref int index)
    {
        if (Word(text, ref index, "("))
        {
            var inner = Or(text, ref index);
            if (!Word(text, ref index, ")"))
                throw new FormatException();
            return inner;
        }
        var left = Quoted(text, ref index);
        var equal = Word(text, ref index, "==");
        if (!equal && !Word(text, ref index, "!="))
            throw new FormatException();
        var right = Quoted(text, ref index);
        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase) == equal;
    }

    private static string Quoted(string text, ref int index)
    {
        Blanks(text, ref index);
        if (index >= text.Length || text[index] is not ('\'' or '"'))
            throw new FormatException();
        var quote = text[index];
        var end = text.IndexOf(quote, index + 1);
        if (end < 0)
            throw new FormatException();
        var value = text[(index + 1)..end];
        index = end + 1;
        return value;
    }
}
