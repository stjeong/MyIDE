using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using FullTypeName = ICSharpCode.Decompiler.TypeSystem.FullTypeName;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MyIDE;

// The source of a symbol that is defined in an assembly, not in the solution (F12): the assembly is
// the one the project of the file refers to. Its source is fetched from the source server its PDB
// names (Source Link), and when there is no such PDB the type is decompiled to C#.
internal static class MetadataSource
{
    // Types: the type and the types it is nested in, outermost first, as metadata names it ("List`1").
    // Member: null for the type itself, ".ctor" for a constructor. Parameters: the names of the
    // parameters of a method or indexer. Fallback: the assembly MyIDE itself looked the symbol up in.
    internal sealed record Symbol(string Namespace, IReadOnlyList<string> Types, string? Member, string Kind,
        IReadOnlyList<string>? Parameters, string AssemblyName, string? Fallback)
    {
        public string Display => Member is null or ".ctor" ? Types[^1] : Member;
    }

    internal sealed record Found(string Path, int Start, int Length, string Note);

    private static readonly string Cache = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE", "metadata");

    private static readonly Dictionary<string, (string Stamp, Task<ProjectReferences?> References)> Projects =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime Written, long Length, MetadataReference Reference)> Images =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid EmbeddedSourceKind = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");

    private sealed record ProjectReferences(IReadOnlyList<string> Paths, string? OutputDirectory, string Framework, string Version,
        string Usings);

    // What was fetched or decompiled here is shown, not edited.
    public static bool IsGenerated(string path) => path.StartsWith(Cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static Symbol? Describe(ISymbol symbol, Compilation compilation)
    {
        symbol = symbol.OriginalDefinition;
        if (symbol is IMethodSymbol { ReducedFrom: { } full })
            symbol = full.OriginalDefinition;
        // An accessor means its property or event.
        if (symbol is IMethodSymbol { AssociatedSymbol: { } owner })
            symbol = owner;
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null || symbol.ContainingAssembly is not { } assembly)
            return null;
        var types = new List<string>();
        for (var at = type; at is not null; at = at.ContainingType)
            types.Insert(0, at.MetadataName);
        var parameters = symbol switch
        {
            IMethodSymbol method => method.Parameters.Select(parameter => parameter.Name).ToArray(),
            IPropertySymbol { IsIndexer: true } indexer => indexer.Parameters.Select(parameter => parameter.Name).ToArray(),
            _ => null
        };
        var member = symbol is INamedTypeSymbol ? null
            : symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } ? ".ctor" : symbol.MetadataName;
        return new Symbol(type.ContainingNamespace is { IsGlobalNamespace: false } space ? space.ToDisplayString() : "", types, member,
            symbol.Kind.ToString(), parameters, assembly.Name,
            (compilation.GetMetadataReference(assembly) as PortableExecutableReference)?.FilePath);
    }

    // Null with a reason when neither the source nor the assembly could be had.
    public static async Task<(Found? Found, string? Reason)> FindAsync(Symbol symbol, string? projectPath, string? solutionPath,
        CancellationToken token)
    {
        try
        {
            var references = projectPath is null ? null : await ReferencesOfAsync(projectPath, solutionPath ?? projectPath).WaitAsync(token);
            var assembly = await Task.Run(() => Locate(symbol, references), token);
            if (assembly is null)
                return (null, $"'{symbol.Display}'이(가) 정의된 어셈블리 파일을 찾지 못했습니다 ({symbol.AssemblyName}).");

            string? why = null;
            try
            {
                if (await FromSourceServerAsync(symbol, assembly, token) is { } source)
                    return (source, null);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or BadImageFormatException or JsonException
                or InvalidDataException or UnauthorizedAccessException || error is OperationCanceledException && !token.IsCancellationRequested)
            {
                // No source from a server: the decompiler still has the assembly.
                why = error.Message;
            }
            var decompiled = await Task.Run(() => Decompile(symbol, assembly), token);
            return decompiled is null ? (null, $"'{symbol.Display}'을(를) 디컴파일하지 못했습니다 ({assembly}).{(why is null ? "" : " " + why)}")
                : (decompiled, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException
            or InvalidOperationException or DecompilerException or NotSupportedException or ArgumentException)
        {
            return (null, $"'{symbol.Display}'의 소스를 만들지 못했습니다. {error.Message}");
        }
    }

    // ---- which assembly ----

    private static Task<ProjectReferences?> ReferencesOfAsync(string projectPath, string solutionPath)
    {
        // Asked again once the project or what was restored for it has changed.
        var stamp = string.Join('|', new[] { projectPath, Path.Combine(Path.GetDirectoryName(projectPath)!, "obj", "project.assets.json") }
            .Select(file =>
            {
                try { return File.GetLastWriteTimeUtc(file).Ticks; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0L; }
            }));
        lock (Projects)
        {
            if (!Projects.TryGetValue(projectPath, out var known) || known.Stamp != stamp ||
                known.References.IsCompleted && known.References.Result is null)
                Projects[projectPath] = known = (stamp, Task.Run(() => SolutionLoader.ReferencePathsAsync(projectPath, solutionPath, CancellationToken.None))
                    .ContinueWith(task => task.Status == TaskStatus.RanToCompletion && task.Result is { } found
                        ? new ProjectReferences(found.Paths, found.OutputDirectory, found.Framework, found.Version, found.Usings) : null,
                        TaskScheduler.Default));
            return known.References;
        }
    }

    // A build may have made assemblies that were not there before: the projects are asked again.
    public static void Forget()
    {
        lock (Projects)
            Projects.Clear();
    }

    // The assemblies the project is compiled against; null when MSBuild cannot tell.
    public static async Task<IReadOnlyList<string>?> ReferencePathsAsync(string projectPath, string solutionPath) =>
        (await ReferencesOfAsync(projectPath, solutionPath))?.Paths;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, bool Managed)> Managed =
        new(StringComparer.OrdinalIgnoreCase);

    // For completion: the references, and with them the libraries that lie in the output folder
    // under a name that is not referred to. A project whose packages are no longer where they were
    // restored to has lost those references, but what was built with them is still there.
    public static async Task<IReadOnlyList<string>?> CompletionPathsAsync(string projectPath, string solutionPath)
    {
        if (await ReferencesOfAsync(projectPath, solutionPath) is not { } references)
            return null;
        if (references.OutputDirectory is not { } output)
            return references.Paths;
        return await Task.Run(() =>
        {
            var paths = references.Paths.Where(File.Exists).ToList();
            var names = paths.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // What the project itself is built to is its sources, not a library.
            names.Add(Path.GetFileNameWithoutExtension(projectPath));
            try
            {
                foreach (var library in Directory.EnumerateFiles(output, "*.dll").Order(StringComparer.OrdinalIgnoreCase))
                {
                    // Next to a program of the same name it is that program: another project of the solution.
                    if (!names.Add(Path.GetFileNameWithoutExtension(library)) || File.Exists(Path.ChangeExtension(library, ".exe")))
                        continue;
                    var written = File.GetLastWriteTimeUtc(library);
                    if (!Managed.TryGetValue(library, out var known) || known.Written != written)
                        Managed[library] = known = (written, IsManaged(library));
                    if (known.Managed)
                        paths.Add(library);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return (IReadOnlyList<string>)paths;
        });

        static bool IsManaged(string path)
        {
            try
            {
                System.Reflection.AssemblyName.GetAssemblyName(path);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                return false;
            }
        }
    }

    // The "global using" lines of the project, which its sources do not have: the build writes them
    // from <ImplicitUsings> and <Using>. Empty when there are none or MSBuild cannot tell.
    public static async Task<string> GlobalUsingsAsync(string projectPath, string solutionPath) =>
        (await ReferencesOfAsync(projectPath, solutionPath))?.Usings ?? "";

    // The comments of an assembly, which are in the XML file a compiler writes beside it. The
    // assemblies a program runs with have none: those of the reference pack of .NET are taken.
    internal static DocumentationProvider? DocumentationOf(string assembly)
    {
        try
        {
            var beside = Path.ChangeExtension(assembly, ".xml");
            if (File.Exists(beside))
                return XmlDocumentationProvider.CreateFromFile(beside);
            // …\dotnet\shared\Microsoft.NETCore.App\10.0.1\X.dll → …\dotnet\packs\Microsoft.NETCore.App.Ref\10.0.1\ref\net10.0\X.xml
            if (Path.GetDirectoryName(assembly) is not { } home || Path.GetDirectoryName(home) is not { } framework ||
                Path.GetDirectoryName(framework) is not { } shared || !Path.GetFileName(shared).Equals("shared", StringComparison.OrdinalIgnoreCase))
                return null;
            var packs = Path.Combine(Path.GetDirectoryName(shared)!, "packs", Path.GetFileName(framework) + ".Ref");
            if (!Directory.Exists(packs))
                return null;
            var name = Path.GetFileName(beside);
            // The pack of the same version, else the newest that is not newer, else any.
            var wanted = Version.TryParse(Path.GetFileName(home).Split('-')[0], out var parsed) ? parsed : null;
            foreach (var pack in Directory.EnumerateDirectories(packs)
                         .Select(pack => (Path: pack, Version: Version.TryParse(Path.GetFileName(pack).Split('-')[0], out var version) ? version : new Version()))
                         .OrderBy(pack => wanted is null || pack.Version <= wanted ? 0 : 1).ThenByDescending(pack => pack.Version))
            {
                var reference = Path.Combine(pack.Path, "ref");
                if (!Directory.Exists(reference))
                    continue;
                foreach (var target in Directory.EnumerateDirectories(reference))
                {
                    if (File.Exists(Path.Combine(target, name)))
                        return XmlDocumentationProvider.CreateFromFile(Path.Combine(target, name));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    // The assembly as it is on disk now: read again after it was written (built) anew. The bytes
    // are kept, not the file, so that a build can still replace it.
    public static MetadataReference? ReferenceTo(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return null;
            lock (Images)
            {
                if (Images.TryGetValue(path, out var known) && known.Written == file.LastWriteTimeUtc && known.Length == file.Length)
                    return known.Reference;
            }
            var reference = MetadataReference.CreateFromImage(File.ReadAllBytes(path), documentation: DocumentationOf(path), filePath: path);
            lock (Images)
                Images[path] = (file.LastWriteTimeUtc, file.Length, reference);
            return reference;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    // False for what comes with a framework or a package: its source is not in the solution.
    public static bool MayBeBuiltHere(string? path) => path is not null &&
        !path.Contains(@"\packs\", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains(@"\Reference Assemblies\", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains(@"\.nuget\packages\", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith(Path.GetDirectoryName(typeof(object).Assembly.Location)!, StringComparison.OrdinalIgnoreCase);

    // The file that holds the code of the type: from what the project refers to, else from where
    // MyIDE found it. A reference assembly has no code, so the one that is run stands for it; and
    // a type that was moved is followed to where it went.
    private static string? Locate(Symbol symbol, ProjectReferences? references)
    {
        var candidates = (references?.Paths ?? [])
            .OrderBy(path => Path.GetFileNameWithoutExtension(path).Equals(symbol.AssemblyName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Concat(symbol.Fallback is null ? [] : [symbol.Fallback]);
        foreach (var candidate in candidates.Where(File.Exists))
        {
            var holds = Holds(candidate, symbol);
            if (holds is null)
                continue;
            var path = Implementation(candidate, references);
            // Followed while the type is only passed on ("System.Runtime" to "System.Private.CoreLib").
            for (var hop = 0; hop < 6 && path is not null; hop++)
            {
                var there = Holds(path, symbol);
                if (there is null)
                    break;
                if (there.Length == 0)
                    return path;
                var directory = Path.GetDirectoryName(path)!;
                path = new[] { Path.Combine(directory, there + ".dll"), Path.Combine(Path.GetDirectoryName(candidate)!, there + ".dll") }
                    .FirstOrDefault(File.Exists) is { } next ? Implementation(next, references) : null;
            }
            // Nothing better than what was referred to: it may still have code (a package without "ref").
            if (holds.Length == 0)
                return candidate;
        }
        return null;
    }

    // "": the type is defined in the file. A name: it is forwarded to that assembly. Null: not here.
    private static string? Holds(string path, Symbol symbol)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var image = new PEReader(stream);
            if (!image.HasMetadata)
                return null;
            var reader = image.GetMetadataReader();
            if (FindType(reader, symbol) is not null)
                return "";
            foreach (var handle in reader.ExportedTypes)
            {
                var exported = reader.GetExportedType(handle);
                if (exported.IsForwarder && exported.Implementation.Kind == HandleKind.AssemblyReference &&
                    reader.GetString(exported.Name) == symbol.Types[0] && reader.GetString(exported.Namespace) == symbol.Namespace)
                    return reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private static TypeDefinitionHandle? FindType(MetadataReader reader, Symbol symbol)
    {
        TypeDefinitionHandle? found = null;
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (!type.IsNested && reader.GetString(type.Name) == symbol.Types[0] && reader.GetString(type.Namespace) == symbol.Namespace)
            {
                found = handle;
                break;
            }
        }
        foreach (var name in symbol.Types.Skip(1))
        {
            if (found is null)
                return null;
            found = reader.GetTypeDefinition(found.Value).GetNestedTypes()
                .Cast<TypeDefinitionHandle?>().FirstOrDefault(nested => reader.GetString(reader.GetTypeDefinition(nested!.Value).Name) == name);
        }
        return found;
    }

    // The assembly with code for one that only declares.
    private static string? Implementation(string path, ProjectReferences? references)
    {
        var file = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path)!;
        var parts = directory.Split(Path.DirectorySeparatorChar);
        // dotnet\packs\Microsoft.NETCore.App.Ref\10.0.0\ref\net10.0 → dotnet\shared\Microsoft.NETCore.App\10.0.x
        var packs = Array.FindLastIndex(parts, part => part.Equals("packs", StringComparison.OrdinalIgnoreCase));
        if (packs > 0 && packs + 2 < parts.Length && parts[packs + 1].EndsWith(".Ref", StringComparison.OrdinalIgnoreCase))
        {
            var shared = Path.Combine(string.Join(Path.DirectorySeparatorChar, parts[..packs]), "shared", parts[packs + 1][..^4]);
            if (Version.TryParse(parts[packs + 2].Split('-')[0], out var wanted) && Directory.Exists(shared))
            {
                var best = Directory.GetDirectories(shared)
                    .Select(found => (Path: found, Version: Version.TryParse(Path.GetFileName(found).Split('-')[0], out var version) ? version : null))
                    .Where(found => found.Version is not null && File.Exists(Path.Combine(found.Path, file)))
                    .OrderBy(found => found.Version!.Major == wanted.Major && found.Version.Minor == wanted.Minor ? 0 : 1)
                    .ThenByDescending(found => found.Version).FirstOrDefault();
                if (best.Path is not null)
                    return Path.Combine(best.Path, file);
            }
            return null;
        }
        // Reference Assemblies\Microsoft\Framework\.NETFramework\v4.x → the framework that is installed.
        if (directory.Contains(@"\Reference Assemblies\Microsoft\Framework\", StringComparison.OrdinalIgnoreCase))
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var old = references?.Version is { } version && (version.StartsWith("v2", StringComparison.Ordinal) || version.StartsWith("v3", StringComparison.Ordinal));
            string[] roots = [Path.Combine(windows, "Microsoft.NET", "Framework64", old ? "v2.0.50727" : "v4.0.30319"),
                Path.Combine(windows, "Microsoft.NET", "Framework", old ? "v2.0.50727" : "v4.0.30319")];
            foreach (var root in roots.Where(Directory.Exists))
            {
                if (new[] { Path.Combine(root, file), Path.Combine(root, "WPF", file) }.FirstOrDefault(File.Exists) is { } installed)
                    return installed;
            }
            var name = Path.GetFileNameWithoutExtension(file);
            foreach (var gac in new[] { @"Microsoft.NET\assembly\GAC_MSIL", @"Microsoft.NET\assembly\GAC_64", @"assembly\GAC_MSIL" }
                         .Select(part => Path.Combine(windows, part, name)).Where(Directory.Exists))
            {
                if (Directory.GetFiles(gac, file, SearchOption.AllDirectories).OrderDescending().FirstOrDefault() is { } installed)
                    return installed;
            }
            return null;
        }
        // A package: ...\ref\net8.0\X.dll → ...\lib\net8.0\X.dll, or what was copied beside the program.
        if (parts.Length > 2 && parts[^2].Equals("ref", StringComparison.OrdinalIgnoreCase))
        {
            var lib = Path.Combine(string.Join(Path.DirectorySeparatorChar, parts[..^2]), "lib", parts[^1], file);
            if (File.Exists(lib))
                return lib;
            return references?.OutputDirectory is { } output && File.Exists(Path.Combine(output, file)) ? Path.Combine(output, file) : path;
        }
        return path;
    }

    // ---- the source server ----

    private static async Task<Found?> FromSourceServerAsync(Symbol symbol, string assembly, CancellationToken token)
    {
        using var stream = File.OpenRead(assembly);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        if (FindType(metadata, symbol) is not { } type)
            return null;
        using var provider = await OpenPdbAsync(image, assembly, token);
        if (provider is null)
            return null;
        var pdb = provider.GetMetadataReader();

        // The method that is meant, else any of the type: it tells the file.
        var methods = metadata.GetTypeDefinition(type).GetMethods().ToList();
        var wanted = methods.Where(handle => IsMember(metadata, handle, symbol)).ToList();
        var exact = wanted.Count > 0;
        (DocumentHandle Document, int Line)? place = null;
        foreach (var handle in exact ? wanted : methods)
        {
            var debug = pdb.GetMethodDebugInformation(handle);
            if (debug.SequencePointsBlob.IsNil)
                continue;
            var point = debug.GetSequencePoints().FirstOrDefault(point => !point.IsHidden && !point.Document.IsNil);
            if (point.Document.IsNil)
                continue;
            place = (point.Document, point.StartLine);
            break;
        }
        if (place is null)
            return null;

        var document = pdb.GetDocument(place.Value.Document);
        var name = pdb.GetString(document.Name);
        string? text = null, origin = null;
        foreach (var handle in pdb.GetCustomDebugInformation(place.Value.Document))
        {
            var information = pdb.GetCustomDebugInformation(handle);
            if (pdb.GetGuid(information.Kind) == EmbeddedSourceKind)
            {
                var bytes = pdb.GetBlobBytes(information.Value);
                var size = BitConverter.ToInt32(bytes, 0);
                using var data = new MemoryStream(bytes, 4, bytes.Length - 4);
                using var plain = new MemoryStream();
                if (size == 0)
                    data.CopyTo(plain);
                else
                {
                    using var inflate = new DeflateStream(data, CompressionMode.Decompress);
                    inflate.CopyTo(plain);
                }
                text = EditorFile.Decode(plain.ToArray())?.Text;
                origin = "PDB에 포함된 소스";
            }
        }
        var local = Path.Combine(Cache, "source",
            Safe(Path.GetFileNameWithoutExtension(assembly)) + "_" + metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString("N")[..8],
            Safe(Path.GetFileName(name.Replace('\\', '/'))));
        if (text is null)
        {
            if (SourceLinkUrl(pdb, name) is not { } url)
                return null;
            origin = url;
            // One file name may come from several directories: the address tells them apart.
            local = Path.Combine(Path.GetDirectoryName(local)!,
                Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..8], Path.GetFileName(local));
            if (!File.Exists(local))
            {
                var bytes = await Http.GetByteArrayAsync(url, token);
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                await File.WriteAllBytesAsync(local, bytes, token);
            }
            text = (await EditorFile.ReadAsync(local))?.Text;
        }
        else if (!File.Exists(local))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            await File.WriteAllTextAsync(local, text, token);
        }
        if (text is null)
            return null;

        var span = Declaration(text, symbol, exact ? place.Value.Line : null);
        return new Found(local, span.Start, span.Length, $"{symbol.Display} · 소스 서버의 소스 ({origin}) · {assembly}");
    }

    private static bool IsMember(MetadataReader reader, MethodDefinitionHandle handle, Symbol symbol)
    {
        if (symbol.Member is null)
            return false;
        var method = reader.GetMethodDefinition(handle);
        var name = reader.GetString(method.Name);
        var matches = symbol.Kind switch
        {
            "Method" => name == symbol.Member || symbol.Member == ".ctor" && name is ".ctor" or ".cctor",
            "Property" => name == "get_" + symbol.Member || name == "set_" + symbol.Member,
            "Event" => name == "add_" + symbol.Member,
            _ => false
        };
        if (!matches || symbol.Kind != "Method" || symbol.Parameters is null)
            return matches;
        // Overloads are told apart by the names of their parameters.
        var names = method.GetParameters().Select(reader.GetParameter).Where(parameter => parameter.SequenceNumber > 0)
            .OrderBy(parameter => parameter.SequenceNumber).Select(parameter => reader.GetString(parameter.Name));
        return names.SequenceEqual(symbol.Parameters);
    }

    // The PDB in the assembly, beside it, kept from before, or from a symbol server. Only the
    // portable kind, which is the one that carries Source Link.
    private static async Task<MetadataReaderProvider?> OpenPdbAsync(PEReader image, string assembly, CancellationToken token)
    {
        if (image.TryOpenAssociatedPortablePdb(assembly, path => File.Exists(path) ? File.OpenRead(path) : null, out var provider, out _) &&
            provider is not null)
            return provider;

        var entries = image.ReadDebugDirectory();
        var code = entries.FirstOrDefault(entry => entry.Type == DebugDirectoryEntryType.CodeView && entry.IsPortableCodeView);
        if (code.DataSize == 0)
            return null;
        var view = image.ReadCodeViewDebugDirectoryData(code);
        var file = Path.GetFileName(view.Path.Replace('\\', '/'));
        if (file.Length == 0)
            return null;
        var key = $"{file}/{view.Guid:N}FFFFFFFF/{file}";
        var kept = Path.Combine(Cache, "symbols", Safe(file), view.Guid.ToString("N"), Safe(file));
        if (!File.Exists(kept))
        {
            var checksums = entries.Where(entry => entry.Type == DebugDirectoryEntryType.PdbChecksum)
                .Select(entry => image.ReadPdbChecksumDebugDirectoryData(entry))
                .Select(sum => $"{sum.AlgorithmName}:{Convert.ToHexString(sum.Checksum.AsSpan())}").ToArray();
            byte[]? bytes = null;
            foreach (var server in new[] { "https://msdl.microsoft.com/download/symbols/", "https://symbols.nuget.org/download/symbols/" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, server + key);
                if (checksums.Length > 0)
                    request.Headers.TryAddWithoutValidation("SymbolChecksum", string.Join(";", checksums));
                using var response = await Http.SendAsync(request, token);
                if (!response.IsSuccessStatusCode)
                    continue;
                bytes = await response.Content.ReadAsByteArrayAsync(token);
                break;
            }
            // "BSJB": the metadata of a portable PDB.
            if (bytes is not { Length: > 4 } || bytes[0] != 'B' || bytes[1] != 'S' || bytes[2] != 'J' || bytes[3] != 'B')
                return null;
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            await File.WriteAllBytesAsync(kept, bytes, token);
        }
        return MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(kept));
    }

    // {"documents": {"/_/*": "https://raw.githubusercontent.com/o/r/commit/*"}}
    private static string? SourceLinkUrl(MetadataReader pdb, string document)
    {
        foreach (var handle in pdb.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
        {
            var information = pdb.GetCustomDebugInformation(handle);
            if (pdb.GetGuid(information.Kind) != SourceLinkKind)
                continue;
            using var json = JsonDocument.Parse(pdb.GetBlobBytes(information.Value));
            if (!json.RootElement.TryGetProperty("documents", out var documents) || documents.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var map in documents.EnumerateObject().OrderByDescending(map => map.Name.Length))
            {
                if (map.Value.GetString() is not { } address)
                    continue;
                string? url = null;
                if (map.Name.EndsWith('*'))
                {
                    var prefix = map.Name[..^1];
                    if (document.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        url = address.Replace("*", string.Join('/',
                            document[prefix.Length..].Replace('\\', '/').Split('/').Select(Uri.EscapeDataString)));
                }
                else if (map.Name.Equals(document, StringComparison.OrdinalIgnoreCase))
                    url = address;
                if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps)
                    return url;
            }
        }
        return null;
    }

    // ---- the decompiler ----

    private static Found? Decompile(Symbol symbol, string assembly)
    {
        string mvid;
        using (var stream = File.OpenRead(assembly))
        using (var image = new PEReader(stream))
        {
            var reader = image.GetMetadataReader();
            if (FindType(reader, symbol) is null)
                return null;
            mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("N")[..8];
        }
        var name = (symbol.Namespace.Length > 0 ? symbol.Namespace + "." : "") + symbol.Types[0];
        var local = Path.Combine(Cache, "decompiled", Safe(Path.GetFileNameWithoutExtension(assembly)) + "_" + mvid, Safe(name) + ".cs");
        string text;
        if (File.Exists(local))
            text = File.ReadAllText(local);
        else
        {
            var decompiler = new CSharpDecompiler(assembly, new DecompilerSettings { ThrowOnAssemblyResolveErrors = false });
            text = $"// {assembly}\r\n// 소스가 없어 어셈블리를 디컴파일한 코드입니다 (ILSpy).\r\n\r\n" +
                   decompiler.DecompileTypeAsString(new FullTypeName(name));
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            File.WriteAllText(local, text, new UTF8Encoding(true));
        }
        var span = Declaration(text, symbol, null);
        return new Found(local, span.Start, span.Length, $"{symbol.Display} · 디컴파일한 코드 · {assembly}");
    }

    // ---- where in the text ----

    // The name of the declaration: of the member that holds the line when one is known, else by
    // the names. The start of the text when it is not found.
    private static (int Start, int Length) Declaration(string text, Symbol symbol, int? line)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        var source = root.GetText();
        if (line is { } known && known >= 1 && known <= source.Lines.Count)
        {
            var at = source.Lines[known - 1];
            var written = at.ToString();
            var holder = root.FindToken(at.Start + (written.Length - written.TrimStart().Length)).Parent?
                .AncestorsAndSelf().Select(NameOf).FirstOrDefault(name => name is not null);
            return holder is { } token ? (token.SpanStart, token.Span.Length) : (at.Start, 0);
        }

        var typeName = symbol.Types[^1].Split('`')[0];
        var wanted = symbol.Member is null or ".ctor" ? typeName : symbol.Member;
        var found = root.DescendantNodes().Select(node => (Node: node, Name: NameOf(node)))
            .Where(item => item.Name is { } token && token.ValueText == wanted)
            // The type itself, or a member of it and not of another type in the file.
            .Where(item => symbol.Member is null ? item.Node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax
                : symbol.Member == ".ctor" ? item.Node is ConstructorDeclarationSyntax
                : item.Node is not (BaseTypeDeclarationSyntax or ConstructorDeclarationSyntax) &&
                  item.Node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == typeName)
            .OrderBy(item => symbol.Parameters is null || item.Node is not BaseMethodDeclarationSyntax method ? 0
                : method.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText).SequenceEqual(symbol.Parameters) ? 0
                : method.ParameterList.Parameters.Count == symbol.Parameters.Count ? 1 : 2)
            .FirstOrDefault();
        return found.Name is { } name ? (name.SpanStart, name.Span.Length) : (0, 0);

        static SyntaxToken? NameOf(SyntaxNode node) => node switch
        {
            MethodDeclarationSyntax method => method.Identifier,
            ConstructorDeclarationSyntax constructor => constructor.Identifier,
            DestructorDeclarationSyntax destructor => destructor.Identifier,
            PropertyDeclarationSyntax property => property.Identifier,
            EventDeclarationSyntax @event => @event.Identifier,
            IndexerDeclarationSyntax indexer => indexer.ThisKeyword,
            OperatorDeclarationSyntax @operator => @operator.OperatorToken,
            ConversionOperatorDeclarationSyntax conversion => conversion.OperatorKeyword,
            VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier,
            EnumMemberDeclarationSyntax member => member.Identifier,
            BaseTypeDeclarationSyntax type => type.Identifier,
            DelegateDeclarationSyntax @delegate => @delegate.Identifier,
            _ => null
        };
    }

    private static string Safe(string name) =>
        string.Concat(name.Select(letter => Array.IndexOf(Path.GetInvalidFileNameChars(), letter) >= 0 ? '_' : letter));
}
