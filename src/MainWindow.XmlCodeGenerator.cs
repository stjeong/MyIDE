using System.IO;
using System.Text;
using System.Xml;
using System.Windows;
using System.Xml.Xsl;

namespace MyIDE;

// The "XmlCodeGenerator" custom tool: when an .xml file whose project item has
// <Generator>XmlCodeGenerator</Generator> is saved and an .xslt of the same name is beside it, the
// two are transformed into a .cs of that name.
public partial class MainWindow
{
    private async void RunXmlCodeGenerator(string xmlPath)
    {
        if (!Path.GetExtension(xmlPath).Equals(".xml", StringComparison.OrdinalIgnoreCase) || FindProjectOf(xmlPath) is not { Path: { } project })
            return;
        var xslt = Path.ChangeExtension(xmlPath, ".xslt");
        string? named = null;
        var output = Path.ChangeExtension(xmlPath, ".cs");
        var name = Path.GetFileName(xmlPath);
        try
        {
            var item = await FileItemProperties.ReadAsync(project, xmlPath);
            if (!item.Values.Any(value => value.Name == "Generator" && value.Text.Trim().Equals("XmlCodeGenerator", StringComparison.OrdinalIgnoreCase)))
                return;
            // <?xcg-xsltFileName Name?> in the .xml names the style sheet; else the one of the same name.
            named = await Task.Run(() => StyleSheetNamedIn(xmlPath));
            if (named is not null)
            {
                xslt = Path.GetFullPath(named.EndsWith(".xslt", StringComparison.OrdinalIgnoreCase) ? named : named + ".xslt",
                    Path.GetDirectoryName(xmlPath)!);
                if (!File.Exists(xslt))
                {
                    Status.Text = $"{name} · XmlCodeGenerator 실패: xcg-xsltFileName이 가리키는 {xslt} 파일이 없습니다.";
                    return;
                }
            }
            else if (!File.Exists(xslt))
                return;
            // <ExternalSource>Other.xml</ExternalSource> in the .xml: that file is transformed in its place.
            var source = xmlPath;
            if (await Task.Run(() => ExternalSourceNamedIn(xmlPath)) is { } external)
            {
                source = Path.GetFullPath(external, Path.GetDirectoryName(xmlPath)!);
                if (!File.Exists(source))
                {
                    Status.Text = $"{name} · XmlCodeGenerator 실패: <ExternalSource>가 가리키는 {source} 파일이 없습니다.";
                    return;
                }
            }

            // With scripts allowed the .NET Framework does it, which alone can run them.
            var scripts = settings.AllowXsltScripts;
            var changed = await Task.Run(() =>
            {
                if (scripts)
                    return TransformWithFramework(source, xslt, output);
                var transform = new XslCompiledTransform();
                // document() and xsl:include read files beside the style sheet; scripts are not run.
                transform.Load(xslt, new XsltSettings(enableDocumentFunction: true, enableScript: false), new XmlUrlResolver());
                using var buffer = new MemoryStream();
                using (var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore }))
                    transform.Transform(reader, new XsltArgumentList(), buffer);
                var bytes = buffer.ToArray();
                // The same code as before leaves the file, and its time, alone.
                if (File.Exists(output) && File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes))
                    return false;
                File.WriteAllBytes(output, bytes);
                return true;
            });
            if (closing)
                return;
            if (changed)
            {
                // An editor that shows the .cs without changes of its own shows the new code.
                if (FindEditorTab(output)?.Tag is EditorTab { Editor.IsModified: false } open &&
                    (await EditorFile.ReadAsync(output))?.Text is { } text && !closing)
                {
                    open.Editor.Document.Text = text;
                    open.Editor.IsModified = false;
                    UpdateEditorCaption(open);
                }
                RefreshGitStatus();
            }
            Status.Text = changed ? $"저장됨 · {name} → {Path.GetFileName(output)} 생성 (XmlCodeGenerator)"
                : $"저장됨 · {name} · {Path.GetFileName(output)}은(는) 바뀐 것이 없습니다 (XmlCodeGenerator)";
        }
        catch (Exception error) when (error is XsltException or XmlException or IOException or UnauthorizedAccessException
            or InvalidDataException or NotSupportedException or EncoderFallbackException or PlatformNotSupportedException)
        {
            if (closing)
                return;
            var where = error is XsltException { LineNumber: > 0 } style ? $" ({Path.GetFileName(style.SourceUri ?? xslt)} {style.LineNumber}행)"
                : error is XmlException { LineNumber: > 0 } xml ? $" ({xml.LineNumber}행)" : "";
            var message = (error.InnerException ?? error).Message;
            // The style sheet has scripts and they are not allowed: the setting that allows them is named.
            if (!settings.AllowXsltScripts && (message.Contains("EnableScript", StringComparison.OrdinalIgnoreCase) ||
                                               message.Contains("script", StringComparison.OrdinalIgnoreCase) && error is XsltException or PlatformNotSupportedException))
            {
                Status.Text = $"{name} · XmlCodeGenerator 실패: {Path.GetFileName(xslt)}에 스크립트가 있습니다. " +
                              "\"도구 > 설정 > 확장\"에서 \"XSLT의 스크립트(msxsl:script) 실행 허용\"을 켜세요.";
                MessageBox.Show(this,
                    $"{Path.GetFileName(xslt)}에 스크립트(msxsl:script)가 있어 {Path.GetFileName(output)}을(를) 만들지 못했습니다.\n\n" +
                    "\"도구 > 설정 > 확장\" 탭에서 \"XSLT의 스크립트(msxsl:script) 실행 허용\"을 켠 뒤 다시 저장하세요.\n\n" + message,
                    "XmlCodeGenerator", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Status.Text = $"{name} · XmlCodeGenerator 실패{where}: {message}";
        }
    }

    // The transform by FxDebug, the helper that runs on the .NET Framework: true when the output changed.
    private static bool TransformWithFramework(string xml, string xslt, string output)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "fxdebug", "x64", "FxDebug.exe");
        if (!File.Exists(tool))
            throw new InvalidDataException($"스크립트를 실행할 도구가 없습니다. ({tool})");
        var temporary = Path.Combine(Path.GetTempPath(), $"myide-xslt-{Guid.NewGuid():N}.tmp");
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(tool)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
                // Scripts and document() read files as the style sheet names them.
                WorkingDirectory = Path.GetDirectoryName(xslt)!
            };
            foreach (var argument in new[] { "--xslt", xml, xslt, temporary, "--scripts" })
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidDataException("FxDebug를 실행할 수 없습니다.");
            var errors = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60000))
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidDataException("변환이 1분 안에 끝나지 않아 중단했습니다.");
            }
            if (process.ExitCode != 0)
                throw new InvalidDataException(errors.TrimStart(':', ' ').Length > 0 ? errors.TrimStart(':', ' ') : $"종료 코드 {process.ExitCode}");
            var bytes = File.ReadAllBytes(temporary);
            if (File.Exists(output) && File.ReadAllBytes(output).AsSpan().SequenceEqual(bytes))
                return false;
            File.WriteAllBytes(output, bytes);
            return true;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidDataException(error.Message, error);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    // What the first <ExternalSource> element of an .xml file holds: its text, or else the value of
    // its first attribute (<ExternalSource Path="..." />); null when there is no such element or it
    // holds nothing.
    private static string? ExternalSourceNamedIn(string xmlPath)
    {
        try
        {
            using var reader = XmlReader.Create(xmlPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "ExternalSource")
                    continue;
                var attribute = reader.MoveToFirstAttribute() && !reader.Name.StartsWith("xmlns", StringComparison.Ordinal) ? reader.Value.Trim() : "";
                reader.MoveToElement();
                var text = reader.IsEmptyElement ? "" : reader.ReadElementContentAsString().Trim();
                return text.Length > 0 ? text : attribute.Length > 0 ? attribute : null;
            }
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
        return null;
    }

    // The value of the processing instruction "xcg-xsltFileName" of an .xml file, without quotes
    // around it; null when the file has none. A file that is not XML has none either: the
    // transform tells what is wrong with it.
    private static string? StyleSheetNamedIn(string xmlPath)
    {
        try
        {
            using var reader = XmlReader.Create(xmlPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction && reader.Name == "xcg-xsltFileName" &&
                    reader.Value.Trim().Trim('"', '\'').Trim() is { Length: > 0 } value)
                    return value;
            }
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private readonly Dictionary<string, (bool Linked, DateTime At)> generatorLinked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> generatorChecks = new(StringComparer.OrdinalIgnoreCase);

    // Whether the project item of an .xml file has the XmlCodeGenerator tool, as last read from its
    // project file. It is asked for often (whether "저장" is enabled), so the answer is kept for a
    // few seconds and read again behind the scenes.
    private bool HasXmlCodeGenerator(string path)
    {
        if (!Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            return false;
        var known = generatorLinked.TryGetValue(path, out var entry);
        if ((!known || DateTime.UtcNow - entry.At > TimeSpan.FromSeconds(5)) && generatorChecks.Add(path))
            _ = CheckXmlCodeGeneratorAsync(path);
        return known && entry.Linked;
    }

    private async Task CheckXmlCodeGeneratorAsync(string path)
    {
        var linked = false;
        try
        {
            if (FindProjectOf(path) is { Path: { } project })
                linked = (await FileItemProperties.ReadAsync(project, path)).Values.Any(value =>
                    value.Name == "Generator" && value.Text.Trim().Equals("XmlCodeGenerator", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }
        finally
        {
            generatorChecks.Remove(path);
        }
        var changed = !generatorLinked.TryGetValue(path, out var before) || before.Linked != linked;
        generatorLinked[path] = (linked, DateTime.UtcNow);
        if (changed && !closing)
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    // A file was saved: the .xml files with the XmlCodeGenerator tool that name it as their
    // <ExternalSource> are transformed again, as their code comes from it.
    private async void RunLinkedXmlCodeGenerators(string changed)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (workspaceRoot is { } root)
            Collect(root);
        if (projects.Count == 0)
            return;
        var linked = await Task.Run(() => projects.SelectMany(GeneratorFilesOf)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(file => !StringComparer.OrdinalIgnoreCase.Equals(file, changed) && File.Exists(file) &&
                           ExternalSourceNamedIn(file) is { } external && SamePath(external, Path.GetDirectoryName(file)!, changed))
            .ToList());
        if (closing)
            return;
        foreach (var file in linked)
            RunXmlCodeGenerator(file);

        void Collect(ExplorerNode node)
        {
            if (node.SourceProject is { Path: { } project })
                projects.Add(project);
            foreach (var child in node.Children)
                Collect(child);
        }

        static bool SamePath(string name, string directory, string path)
        {
            try { return StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(name, directory), Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        }
    }

    // The .xml files a project file gives the XmlCodeGenerator tool, by their full paths. Items named
    // by a wildcard are not followed.
    private static List<string> GeneratorFilesOf(string project)
    {
        var files = new List<string>();
        try
        {
            var directory = Path.GetDirectoryName(project)!;
            foreach (var item in System.Xml.Linq.XDocument.Load(project).Descendants())
            {
                var include = (item.Attribute("Include") ?? item.Attribute("Update"))?.Value;
                var tool = item.Attribute("Generator")?.Value ?? item.Elements().FirstOrDefault(child => child.Name.LocalName == "Generator")?.Value;
                if (include is not { Length: > 0 } || include.Contains('*') || include.Contains('?') || tool is null ||
                    !tool.Trim().Equals("XmlCodeGenerator", StringComparison.OrdinalIgnoreCase) ||
                    !include.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    continue;
                files.Add(Path.GetFullPath(Uri.UnescapeDataString(include), directory));
            }
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return files;
    }
}
