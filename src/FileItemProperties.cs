using System.IO;
using System.Text;
using System.Xml.Linq;

namespace MyIDE;

// What a project file says of one of its files: the item it is (<Compile>, <Content>, ...) and the
// values written on it, as attributes or as child elements (CopyToOutputDirectory, DependentUpon,
// ...). Read for the "속성" pane of the solution explorer, and written back from it.
internal sealed record FileItemProperties(string ProjectPath, string FilePath, string ItemType, bool Recorded,
    bool ByUpdate, bool Sdk, IReadOnlyList<FileItemProperties.Value> Values)
{
    // IsAttribute: written as Name="..." on the element, else as <Name>...</Name> in it.
    internal sealed record Value(string Name, string Text, bool IsAttribute);

    private static readonly string[] Reserved = ["Include", "Update", "Remove", "Exclude", "Condition"];

    public static async Task<FileItemProperties> ReadAsync(string projectPath, string filePath)
    {
        var file = await EditorFile.ReadAsync(projectPath) ?? throw new InvalidDataException($"프로젝트 파일을 읽을 수 없습니다.\n{projectPath}");
        var document = XDocument.Parse(file.Text, LoadOptions.PreserveWhitespace);
        var sdk = IsSdk(document);
        if (Find(document, projectPath, filePath) is not { } element)
            return new FileItemProperties(projectPath, filePath, ImplicitType(filePath), false, false, sdk, []);
        var values = element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration && !Reserved.Contains(attribute.Name.LocalName))
            .Select(attribute => new Value(attribute.Name.LocalName, attribute.Value, true))
            .Concat(element.Elements().Where(child => !child.HasElements).Select(child => new Value(child.Name.LocalName, child.Value, false)))
            .ToArray();
        return new FileItemProperties(projectPath, filePath, element.Name.LocalName, true, element.Attribute("Include") is null, sdk, values);
    }

    // Writes the item type and the values; what is not among the values any more is taken out.
    // False when the project file already says just this.
    public static async Task<bool> WriteAsync(string projectPath, string filePath, string itemType, IReadOnlyList<Value> values)
    {
        var file = await EditorFile.ReadAsync(projectPath) ?? throw new InvalidDataException($"프로젝트 파일을 읽을 수 없습니다.\n{projectPath}");
        var newline = file.Text.Contains("\r\n") ? "\r\n" : "\n";
        var document = XDocument.Parse(file.Text, LoadOptions.PreserveWhitespace);
        var root = document.Root ?? throw new InvalidDataException("프로젝트 파일에 루트 요소가 없습니다.");
        var space = root.Name.Namespace;
        var element = Find(document, projectPath, filePath);
        if (element is null)
        {
            var implicitType = ImplicitType(filePath);
            var sdk = IsSdk(document);
            // Found by the SDK itself and nothing said of it: there is nothing to write.
            if (values.Count == 0 && (!sdk || itemType == implicitType))
                return false;
            var relative = Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, filePath);
            var group = new XElement(space + "ItemGroup");
            // An SDK project has the file already: its values are added to that ("Update"), and for
            // another kind of item it is first taken out of the kind it was found as.
            if (sdk && itemType != implicitType)
                group.Add(new XText(newline + "    "), new XElement(space + implicitType, new XAttribute("Remove", relative)));
            element = new XElement(space + itemType, new XAttribute(sdk && itemType == implicitType ? "Update" : "Include", relative));
            group.Add(new XText(newline + "    "), element, new XText(newline + "  "));
            if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value))
                last.Remove();
            root.Add(new XText(newline + newline + "  "), group, new XText(newline + newline));
        }
        else if (element.Name.LocalName != itemType)
            element.Name = space + itemType;

        // The white space in front of the element tells how deep its children are written.
        var indent = element.PreviousNode is XText before && before.Value.LastIndexOf('\n') is var at && at >= 0
            ? before.Value[(at + 1)..] : "    ";
        foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration &&
                     !Reserved.Contains(attribute.Name.LocalName) && values.All(value => value.Name != attribute.Name.LocalName)).ToList())
            attribute.Remove();
        foreach (var child in element.Elements().Where(child => !child.HasElements && values.All(value => value.Name != child.Name.LocalName)).ToList())
        {
            if (child.PreviousNode is XText space1 && string.IsNullOrWhiteSpace(space1.Value))
                space1.Remove();
            child.Remove();
        }
        foreach (var value in values)
        {
            if (element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == value.Name) is { } attribute)
                attribute.Value = value.Text;
            else if (element.Elements().FirstOrDefault(child => child.Name.LocalName == value.Name) is { } child)
            {
                if (child.Value != value.Text)
                    child.Value = value.Text;
            }
            else if (value.IsAttribute)
                element.SetAttributeValue(value.Name, value.Text);
            else
            {
                // On a line of its own, before the white space that closes the element.
                if (element.LastNode is XText closing && string.IsNullOrWhiteSpace(closing.Value))
                    closing.Remove();
                element.Add(new XText(newline + indent + "  "), new XElement(space + value.Name, value.Text), new XText(newline + indent));
            }
        }
        // No children left: written as an empty element again.
        if (!element.HasElements && element.Nodes().All(node => node is XText text && string.IsNullOrWhiteSpace(text.Value)))
            element.RemoveNodes();

        var updated = ProjectXml.WithRoot(file.Text, root);
        if (updated == file.Text)
            return false;

        var bytes = (byte[])[.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)];
        var temporary = projectPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes);
            File.Move(temporary, projectPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return true;
    }

    // The element whose Include, or else Update, names the file and nothing else.
    // (ProjectXml, below, puts a changed root element back into the text of the file.)
    private static XElement? Find(XDocument document, string projectPath, string filePath)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        XElement? updated = null;
        foreach (var element in document.Descendants().Where(element => element.Parent?.Name.LocalName == "ItemGroup"))
        {
            foreach (var name in new[] { "Include", "Update" })
            {
                if (element.Attribute(name)?.Value.Trim() is not { Length: > 0 } written || written.IndexOfAny(['*', '?', ';', '$', '@', '%']) >= 0)
                    continue;
                try
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(written, directory), filePath))
                        continue;
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }
                if (name == "Include")
                    return element;
                updated ??= element;
            }
        }
        return updated;
    }

    private static bool IsSdk(XDocument document) =>
        document.Root?.Attribute("Sdk") is not null ||
        document.Descendants().Any(element => element.Name.LocalName == "Sdk" ||
            element.Name.LocalName == "Import" && element.Attribute("Sdk") is not null);

    // The kind of item an SDK project takes a file for by itself.
    private static string ImplicitType(string filePath) => Path.GetExtension(filePath).ToLowerInvariant() switch
    {
        ".cs" or ".vb" or ".fs" => "Compile",
        ".resx" => "EmbeddedResource",
        ".xaml" => "Page",
        ".cpp" or ".c" or ".cc" or ".cxx" => "ClCompile",
        ".h" or ".hpp" => "ClInclude",
        _ => "None"
    };
}

internal static class ProjectXml
{
    // The text of a project file with its root element written anew: the declaration, the
    // comments and the white space around the root stay exactly as they were.
    public static string WithRoot(string text, XElement root)
    {
        var name = root.GetPrefixOfNamespace(root.Name.Namespace) is { Length: > 0 } prefix ? $"{prefix}:{root.Name.LocalName}" : root.Name.LocalName;
        var start = -1;
        for (var at = text.IndexOf("<" + name, StringComparison.Ordinal); at >= 0; at = text.IndexOf("<" + name, at + 1, StringComparison.Ordinal))
        {
            var next = at + name.Length + 1;
            if (next < text.Length && (char.IsWhiteSpace(text[next]) || text[next] is '>' or '/'))
            {
                start = at;
                break;
            }
        }
        var close = text.LastIndexOf("</" + name, StringComparison.Ordinal);
        var end = close >= 0 ? text.IndexOf('>', close) : text.LastIndexOf('>');
        if (start < 0 || end < start)
            throw new InvalidDataException("프로젝트 파일의 루트 요소를 찾지 못했습니다.");
        return text[..start] + root.ToString(SaveOptions.DisableFormatting) + text[(end + 1)..];
    }
}
