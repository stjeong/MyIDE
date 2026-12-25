using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows.Input;
using MyIDE.Extensibility;

namespace MyIDE;

// One key with its modifiers, as "Ctrl+M" of "Ctrl+M, 3".
internal readonly record struct KeyStroke(Key Key, ModifierKeys Modifiers)
{
    public override string ToString()
    {
        var name = Key is >= Key.D0 and <= Key.D9 ? ((char)('0' + (Key - Key.D0))).ToString() : Key.ToString();
        return (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
               (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + name;
    }

    // The digits of the number pad are the digits.
    public static Key Normalize(Key key) => key is >= Key.NumPad0 and <= Key.NumPad9 ? Key.D0 + (key - Key.NumPad0) : key;

    public static KeyStroke? Parse(string text)
    {
        var modifiers = ModifierKeys.None;
        Key? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL": modifiers |= ModifierKeys.Control; continue;
                case "SHIFT": modifiers |= ModifierKeys.Shift; continue;
                case "ALT": modifiers |= ModifierKeys.Alt; continue;
            }
            if (key is not null)
                return null;
            if (part.Length == 1 && char.IsAsciiDigit(part[0]))
                key = Key.D0 + (part[0] - '0');
            else if (Enum.TryParse<Key>(part, ignoreCase: true, out var named) && named != Key.None)
                key = Normalize(named);
            else
                return null;
        }
        return key is { } found ? new KeyStroke(found, modifiers) : null;
    }
}

// A command an extension added. Second: the key after the first, for keys such as "Ctrl+M, 3".
// Files: the extensions of the files the command is for, in lower case without the period; null for every file.
internal sealed record ExtensionCommand(string Extension, string Name, KeyStroke? First, KeyStroke? Second, Action<IEditor> Execute,
    IReadOnlyList<string>? Files = null)
{
    public bool AppliesTo(string? path) =>
        Files is null || path is { Length: > 0 } && Files.Contains(Path.GetExtension(path).TrimStart('.').ToLowerInvariant());

    // As shown to the user: "*" or "txt, md".
    public string FilesText => Files is null ? "*" : string.Join(", ", Files);

    public string Keys => First is null ? "" : Second is null ? First.ToString()! : $"{First}, {Second}";
}

// An extension that was loaded, or why it was not.
// Files: the files its commands are for, as "*" or "txt, md".
internal sealed record LoadedExtension(string Name, string Path, string? Problem, string Files = "*");

// The extensions of the editor: DLLs under %LOCALAPPDATA%\MyIDE\extensions, each a folder with a DLL
// of the same name (or a DLL right in the folder), with public classes that are an IExtension.
internal static class Extensions
{
    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE", "extensions");

    public static List<ExtensionCommand> Commands { get; } = [];
    public static List<LoadedExtension> Loaded { get; } = [];

    // The DLLs that are extensions, by name.
    public static IEnumerable<string> Files()
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];
        return System.IO.Directory.EnumerateFiles(Directory, "*.dll")
            .Concat(System.IO.Directory.EnumerateDirectories(Directory)
                .Select(folder => Path.Combine(folder, Path.GetFileName(folder) + ".dll")).Where(File.Exists))
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The folder an extension of this name is installed in.
    public static string FolderOf(string name) => Path.Combine(Directory, name);

    // What is shown as the version of an extension: that of the product without the commit that
    // the build adds, or else that of the assembly.
    public static string VersionOf(string file)
    {
        try
        {
            if (System.Diagnostics.FileVersionInfo.GetVersionInfo(file).ProductVersion is { Length: > 0 } product)
                return product.Split('+')[0];
            return AssemblyName.GetAssemblyName(file).Version?.ToString() ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return "";
        }
    }

    // Whether the DLL is an extension: null when it has a public class that is an IExtension,
    // otherwise why it is none. The DLL is read, not run, in a context that is given up afterwards.
    public static string? Check(string file) => Inspect(file, out _);

    private static string? Inspect(string file, out List<string> beside)
    {
        beside = [];
        var context = new Context(file, collectible: true);
        try
        {
            var assembly = context.LoadMain();
            var found = assembly.GetExportedTypes()
                .Any(type => type is { IsClass: true, IsAbstract: false } && typeof(IExtension).IsAssignableFrom(type));
            if (!found)
                return $"{typeof(IExtension).FullName}을 구현한 public 클래스가 없습니다.";
            // The libraries it uses that lie beside it, and theirs: they are installed with it.
            var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
            var api = typeof(IExtension).Assembly.GetName().Name;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(file) };
            var pending = new Queue<AssemblyName>(assembly.GetReferencedAssemblies());
            while (pending.TryDequeue(out var reference))
            {
                var path = Path.Combine(folder, reference.Name + ".dll");
                if (reference.Name == api || !File.Exists(path) || !seen.Add(path))
                    continue;
                beside.Add(path);
                try
                {
                    foreach (var next in context.Read(path).GetReferencedAssemblies())
                        pending.Enqueue(next);
                }
                catch (Exception error) when (error is BadImageFormatException or IOException or FileLoadException) { }
            }
            return null;
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException
            or FileLoadException or TypeLoadException or ReflectionTypeLoadException or NotSupportedException)
        {
            return error is BadImageFormatException ? ".NET 어셈블리가 아닙니다." : error.Message;
        }
        finally
        {
            context.Unload();
        }
    }

    // Copies the DLL into its folder under that of the extensions, with its symbols and the
    // libraries beside it that it uses. It is an extension: Check has said so.
    public static void Install(string file)
    {
        if (Inspect(file, out var beside) is { } problem)
            throw new BadImageFormatException(problem);
        var target = FolderOf(Path.GetFileNameWithoutExtension(file));
        System.IO.Directory.CreateDirectory(target);
        foreach (var source in beside.Prepend(file))
        {
            File.Copy(source, Path.Combine(target, Path.GetFileName(source)), overwrite: true);
            if (Path.ChangeExtension(source, ".pdb") is var symbols && File.Exists(symbols))
                File.Copy(symbols, Path.Combine(target, Path.GetFileName(symbols)), overwrite: true);
        }
        // Where it came from, to look there for a newer one later.
        File.WriteAllText(Path.Combine(target, SourceFile), Path.GetFullPath(file));
    }

    // In the folder of an extension that was installed from a DLL: the path of that DLL.
    private const string SourceFile = ".source";

    // The DLL an extension was installed from, when it is newer than what is installed: of a
    // higher version, or written later and of no lower version. null: there is none, as when the
    // DLL or its folder is gone.
    public static string? UpdateOf(LoadedExtension extension)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(extension.Path))!;
            var note = Path.Combine(folder, SourceFile);
            if (!StringComparer.OrdinalIgnoreCase.Equals(folder, FolderOf(extension.Name)) || !File.Exists(note))
                return null;
            var source = File.ReadAllText(note).Trim();
            if (source.Length == 0 || !File.Exists(source) || !File.Exists(extension.Path))
                return null;
            var (theirs, ours) = (Number(source), Number(extension.Path));
            if (theirs > ours)
                return source;
            return theirs == ours && File.GetLastWriteTimeUtc(source) > File.GetLastWriteTimeUtc(extension.Path) ? source : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        // Without what follows the numbers, as "-beta" of "1.2.0-beta".
        static Version Number(string file) =>
            Version.TryParse(new string(VersionOf(file).TakeWhile(letter => char.IsAsciiDigit(letter) || letter == '.').ToArray()), out var version)
                ? version : new Version(0, 0);
    }

    // What Uninstall deletes: the folder of the extension, or the DLL of one that lies right in
    // the folder of the extensions.
    public static string RemovalOf(LoadedExtension extension)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(extension.Path))!;
        return StringComparer.OrdinalIgnoreCase.Equals(folder, FolderOf(extension.Name)) ? folder : extension.Path;
    }

    public static void Uninstall(LoadedExtension extension)
    {
        var removed = RemovalOf(extension);
        if (System.IO.Directory.Exists(removed))
            System.IO.Directory.Delete(removed, recursive: true);
        else
        {
            File.Delete(removed);
            File.Delete(Path.ChangeExtension(removed, ".pdb"));
        }
    }

    // Loads them all anew; what was loaded before is left behind. host: makes the host an extension
    // is given, which adds its commands under the name of the extension.
    public static void Load(Func<string, IExtensionHost> host)
    {
        Commands.Clear();
        Loaded.Clear();
        IEnumerable<string> files;
        try
        {
            files = Files();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Loaded.Add(new LoadedExtension("extensions", Directory, error.Message));
            return;
        }
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            try
            {
                var assembly = new Context(file).LoadMain();
                var types = assembly.GetExportedTypes()
                    .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IExtension).IsAssignableFrom(type)).ToArray();
                // A library that some extension uses, lying beside the others.
                if (types.Length == 0)
                    continue;
                var all = new List<string>();
                foreach (var type in types)
                {
                    var from = Commands.Count;
                    ((IExtension)Activator.CreateInstance(type)!).Initialize(host(name));
                    // The files the class says its commands are for.
                    var kinds = FilesOf(type);
                    for (var index = from; index < Commands.Count; index++)
                        Commands[index] = Commands[index] with { Files = kinds };
                    all.AddRange(kinds ?? ["*"]);
                }
                Loaded.Add(new LoadedExtension(name, file, null,
                    all.Contains("*") ? "*" : string.Join(", ", all.Distinct())));
            }
            // An extension is code of someone else: whatever it throws, the others still load.
            catch (Exception error)
            {
                var cause = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
                Commands.RemoveAll(command => command.Extension == name);
                Loaded.Add(new LoadedExtension(name, file, cause.Message));
                AppLog.Error($"확장 {name}을(를) 로드할 수 없습니다.", cause);
            }
        }
    }

    // What [ExtensionFiles] on the class names, as "txt" for "txt", ".txt" and "*.txt"; null for
    // every file: "*" is among them, or there is no attribute or nothing in it.
    private static IReadOnlyList<string>? FilesOf(Type type)
    {
        var named = type.GetCustomAttribute<ExtensionFilesAttribute>()?.Extensions
            .Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).ToArray();
        if (named is null || named.Length == 0 || named.Any(item => item is "*" or "*.*" or ".*"))
            return null;
        return named.Select(item => item.TrimStart('*').TrimStart('.').ToLowerInvariant()).Where(item => item.Length > 0).Distinct().ToArray()
            is { Length: > 0 } files ? files : null;
    }

    // Each extension has its assemblies to itself, read into memory: the files are not held, so
    // the extension can be built again while MyIDE runs. The API it shares with MyIDE is MyIDE's.
    private sealed class Context(string main, bool collectible = false) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(main), collectible)
    {
        private readonly AssemblyDependencyResolver resolver = new(main);

        public Assembly LoadMain() => Read(main);

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IExtension).Assembly.GetName().Name)
                return typeof(IExtension).Assembly;
            var path = resolver.ResolveAssemblyToPath(name);
            if (path is null && name.Name is { } simple &&
                Path.Combine(Path.GetDirectoryName(main)!, simple + ".dll") is var beside && File.Exists(beside))
                path = beside;
            return path is null ? null : Read(path);
        }

        public Assembly Read(string path)
        {
            using var image = new MemoryStream(File.ReadAllBytes(path));
            var symbols = Path.ChangeExtension(path, ".pdb");
            if (!File.Exists(symbols))
                return LoadFromStream(image);
            using var debug = new MemoryStream(File.ReadAllBytes(symbols));
            return LoadFromStream(image, debug);
        }
    }
}
