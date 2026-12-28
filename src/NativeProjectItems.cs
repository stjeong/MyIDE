using System.IO;
using System.Xml.Linq;

namespace MyIDE;

// Files given to a C++ project: each is named in the .vcxproj and, when the project has one, in
// the .vcxproj.filters, there with the filter that takes files of its extension.
internal static class NativeProjectItems
{
    // The kind of item Visual Studio makes of a file, by its extension.
    public static string ItemType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cpp" or ".c" or ".cc" or ".cxx" or ".c++" or ".ixx" or ".cppm" => "ClCompile",
        ".h" or ".hpp" or ".hxx" or ".hh" or ".inl" or ".inc" or ".ipp" => "ClInclude",
        ".rc" => "ResourceCompile",
        ".idl" or ".odl" => "Midl",
        ".ico" or ".bmp" or ".png" or ".jpg" or ".jpeg" or ".gif" or ".cur" => "Image",
        ".txt" => "Text",
        _ => "None"
    };

    // The header every source of the project starts with, when it is built with a precompiled
    // header ("pch.h", "stdafx.h"); null when it is not.
    public static string? PrecompiledHeader(string projectPath)
    {
        try
        {
            var document = XDocument.Load(projectPath);
            if (!document.Descendants().Any(node => node.Name.LocalName == "PrecompiledHeader" &&
                    node.Value.Trim().Equals("Use", StringComparison.OrdinalIgnoreCase)))
                return null;
            if (document.Descendants().FirstOrDefault(node => node.Name.LocalName == "PrecompiledHeaderFile")?.Value.Trim() is
                { Length: > 0 } named && !named.Contains("$("))
                return named;
            var headers = NativeProject.Files(projectPath).Select(file => Path.GetFileName(file.FullPath)).ToList();
            return headers.FirstOrDefault(name => name.Equals("pch.h", StringComparison.OrdinalIgnoreCase)) ??
                   headers.FirstOrDefault(name => name.Equals("stdafx.h", StringComparison.OrdinalIgnoreCase)) ?? "pch.h";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException)
        {
            return null;
        }
    }

    // The edits that name the files in the project, and the files they name: one the project has
    // already is left out.
    public static async Task<(List<RenameEdit> Edits, List<string> Added)> PrepareAsync(string projectPath, IReadOnlyList<string> files)
    {
        projectPath = Path.GetFullPath(projectPath);
        var directory = Path.GetDirectoryName(projectPath)!;
        var known = NativeProject.Files(projectPath).Select(file => file.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = files.Select(file => Path.GetFullPath(file)).Where(known.Add).ToList();
        var edits = new List<RenameEdit>();
        if (added.Count == 0)
            return (edits, added);

        var project = await EditorFile.ReadAsync(projectPath) ?? throw new InvalidDataException($"프로젝트 파일을 읽을 수 없습니다.\n{projectPath}");
        edits.Add(Edit(project, projectPath, Add(project.Text,
            added.Select(file => (ItemType(file), Path.GetRelativePath(directory, file), (string?)null)))));

        var filtersPath = projectPath + ".filters";
        if (File.Exists(filtersPath))
        {
            var filters = NativeProject.Filters(projectPath);
            var file = await EditorFile.ReadAsync(filtersPath) ?? throw new InvalidDataException($"텍스트 파일을 읽을 수 없습니다.\n{filtersPath}");
            edits.Add(Edit(file, filtersPath, Add(file.Text, added.Select(path =>
            {
                var extension = Path.GetExtension(path).TrimStart('.');
                var filter = extension.Length == 0 ? null
                    : filters?.Extensions.FirstOrDefault(entry => entry.Extensions.Contains(extension)).Name;
                return (ItemType(path), Path.GetRelativePath(directory, path), filter);
            }))));
        }
        return (edits, added);

        static RenameEdit Edit(EditorFile file, string path, string updated) =>
            new(path, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(file.Text)],
                [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
    }

    // The text of a project or filters file with the items in it: each in the group that has
    // items of its kind, or in a new group when there is none.
    internal static string Add(string text, IEnumerable<(string Type, string Include, string? Filter)> items)
    {
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var root = document.Root ?? throw new InvalidDataException("프로젝트 파일의 루트 요소를 찾지 못했습니다.");
        var space = root.Name.Namespace;
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        foreach (var kind in items.GroupBy(item => item.Type))
        {
            var group = root.Elements().Where(element => element.Name.LocalName == "ItemGroup")
                .LastOrDefault(element => element.Elements().Any(item => item.Name.LocalName == kind.Key));
            if (group is null)
            {
                group = new XElement(space + "ItemGroup", new XText(newline + "  "));
                // Where Visual Studio writes them: before the targets are imported, else after the last group.
                var targets = root.Elements().FirstOrDefault(element => element.Name.LocalName == "Import" &&
                    (element.Attribute("Project")?.Value ?? "").EndsWith("Microsoft.Cpp.targets", StringComparison.OrdinalIgnoreCase));
                if (targets is not null)
                    targets.AddBeforeSelf(group, new XText(newline + "  "));
                else if (root.Elements().LastOrDefault(element => element.Name.LocalName == "ItemGroup") is { } last)
                    last.AddAfterSelf(new XText(newline + "  "), group);
                else
                {
                    if (root.LastNode is XText closing && string.IsNullOrWhiteSpace(closing.Value))
                        closing.Remove();
                    root.Add(new XText(newline + "  "), group, new XText(newline));
                }
            }
            foreach (var (type, include, filter) in kind)
            {
                var element = new XElement(space + type, new XAttribute("Include", include));
                if (filter is not null)
                    element.Add(new XText(newline + "      "), new XElement(space + "Filter", filter), new XText(newline + "    "));
                // On a line of its own, before the white space that closes the group.
                if (group.LastNode is XText end && string.IsNullOrWhiteSpace(end.Value))
                    end.Remove();
                group.Add(new XText(newline + "    "), element, new XText(newline + "  "));
            }
        }
        return ProjectXml.WithRoot(text, root);
    }

    public static string HeaderText(string newline) => "#pragma once" + newline;

    public static string SourceText(string? precompiled, string newline) =>
        precompiled is null ? "" : $"#include \"{precompiled}\"{newline}";

    // The header and, unless the class is written inline, the source of a new class.
    public static (string Header, string? Source) ClassText(string name, string headerFile, string? baseClass,
        bool virtualDestructor, bool inline, string? precompiled, string newline)
    {
        var heading = "class " + name + (string.IsNullOrWhiteSpace(baseClass) ? "" : " :" + newline + "    public " + baseClass.Trim());
        var destructor = (virtualDestructor ? "virtual " : "") + "~" + name + "()";
        List<string> lines = ["#pragma once", "", .. heading.Split(newline), "{", "public:"];
        if (inline)
            lines.AddRange(["    " + name + "()", "    {", "    }", "", "    " + destructor, "    {", "    }"]);
        else
            lines.AddRange(["    " + name + "();", "    " + destructor + ";"]);
        lines.AddRange(["};", ""]);
        var header = string.Join(newline, lines);
        if (inline)
            return (header, null);

        var source = new List<string>();
        if (precompiled is not null)
            source.Add($"#include \"{precompiled}\"");
        source.AddRange([$"#include \"{headerFile}\"", "", $"{name}::{name}()", "{", "}", "", $"{name}::~{name}()", "{", "}", ""]);
        return (header, string.Join(newline, source));
    }
}
