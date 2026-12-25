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
internal sealed record ExtensionCommand(string Extension, string Name, KeyStroke? First, KeyStroke? Second, Action<IEditor> Execute)
{
    public string Keys => First is null ? "" : Second is null ? First.ToString()! : $"{First}, {Second}";
}

// An extension that was loaded, or why it was not.
internal sealed record LoadedExtension(string Name, string Path, string? Problem);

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
                foreach (var type in types)
                    ((IExtension)Activator.CreateInstance(type)!).Initialize(host(name));
                Loaded.Add(new LoadedExtension(name, file, null));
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

    // Each extension has its assemblies to itself, read into memory: the files are not held, so
    // the extension can be built again while MyIDE runs. The API it shares with MyIDE is MyIDE's.
    private sealed class Context(string main) : AssemblyLoadContext(Path.GetFileNameWithoutExtension(main))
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

        private Assembly Read(string path)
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
