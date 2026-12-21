using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyIDE;

internal enum RunEnvironmentType { Local, Wsl, Ssh }

// Where a folder project is run: this computer, a WSL distribution or another computer over SSH,
// and the go or python that runs it there. Executable empty: the one the PATH there leads to.
// RemoteDirectory: where the project is copied to on the other computer before it runs.
internal sealed record RunEnvironment(string Name, RunEnvironmentType Type, string Executable = "", string Distribution = "",
    string Host = "", int Port = 22, string User = "", string KeyFile = "", string RemoteDirectory = "")
{
    public const string LocalName = "This computer";

    // What is used while no environment has been added.
    public static RunEnvironment ThisComputer { get; } = new(LocalName, RunEnvironmentType.Local);

    [JsonIgnore]
    public string Summary => Type switch
    {
        RunEnvironmentType.Wsl => $"WSL · {(Distribution.Length > 0 ? Distribution : "기본 배포판")}",
        RunEnvironmentType.Ssh => $"SSH · {Target}{(Port != 22 ? ":" + Port : "")} · {RemoteDirectory}",
        _ => "This computer"
    };

    [JsonIgnore]
    public string Target => User.Length > 0 ? $"{User}@{Host}" : Host;
}

// The run environments of a folder project, kept beside its run configurations in the .myide directory.
internal sealed record RunEnvironments(List<RunEnvironment> Items, string? Selected)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    private static string FileOf(string directory) => Path.Combine(directory, ".myide", "environments.json");

    // The one in use: the selected one, else the first, else this computer.
    [JsonIgnore]
    public RunEnvironment Current =>
        Items.FirstOrDefault(item => item.Name == Selected) ?? Items.FirstOrDefault() ?? RunEnvironment.ThisComputer;

    public static RunEnvironments Read(string directory)
    {
        try
        {
            var file = FileOf(directory);
            if (File.Exists(file) && JsonSerializer.Deserialize<RunEnvironments>(File.ReadAllText(file), Options) is { Items: not null } read)
                return read with { Items = [.. read.Items.Where(item => item is { Name.Length: > 0 })] };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the run environments: {0}", error.Message);
        }
        return new RunEnvironments([], null);
    }

    public void Save(string directory)
    {
        var file = FileOf(directory);
        if (Items.Count == 0)
        {
            File.Delete(file);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, Options));
    }
}

// Names of files and words of a command line, as a POSIX system takes them.
internal static class PosixText
{
    // C:\temp\a.txt is /mnt/c/temp/a.txt in WSL; anything else is left as it is.
    public static string ToWsl(string path)
    {
        if (path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]) && (path.Length == 2 || path[2] is '\\' or '/'))
            return $"/mnt/{char.ToLowerInvariant(path[0])}{path[2..].Replace('\\', '/')}".TrimEnd('/') is { Length: > 6 } converted
                ? converted : $"/mnt/{char.ToLowerInvariant(path[0])}/";
        return path;
    }

    // /mnt/c/temp/a.txt is C:\temp\a.txt here.
    public static string FromWsl(string path)
    {
        if (path.StartsWith("/mnt/", StringComparison.Ordinal) && path.Length >= 6 && char.IsAsciiLetter(path[5]) &&
            (path.Length == 6 || path[6] == '/'))
            return $"{char.ToUpperInvariant(path[5])}:{(path.Length > 6 ? path[6..].Replace('/', '\\') : "\\")}";
        return path;
    }

    // One word for a shell, whatever is in it.
    public static string Quote(string word) =>
        word.Length > 0 && word.All(character => char.IsAsciiLetterOrDigit(character) || "_-./:=+,@%".Contains(character))
            ? word : "'" + word.Replace("'", "'\\''") + "'";

    // A directory or file there: "~/x" keeps meaning the home directory.
    public static string QuotePath(string path) =>
        path == "~" ? "\"$HOME\"" : path.StartsWith("~/", StringComparison.Ordinal) ? "\"$HOME\"/" + Quote(path[2..]) : Quote(path);

    // An argument that names a file or directory of this computer, as an absolute path or below the
    // directory the program runs in, is the name of the same in WSL; any other is passed as it is.
    public static string ArgumentForWsl(string argument, string directory)
    {
        try
        {
            if (Path.IsPathFullyQualified(argument) && argument.Length >= 3 && argument[1] == ':')
                return File.Exists(argument) || Directory.Exists(argument) ? ToWsl(argument) : argument;
            if (argument.Contains('\\') && !argument.StartsWith('-') && Path.Combine(directory, argument) is var below &&
                (File.Exists(below) || Directory.Exists(below)))
                return argument.Replace('\\', '/');
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            // Not a path.
        }
        return argument;
    }

    // Lines of a bash script that activate the conda environment a python is in, bin being the
    // directory of that python; they do nothing for a python that is in none. Without a conda to
    // ask, the directory is put first on the PATH.
    public static IEnumerable<string> CondaActivation(string bin)
    {
        var place = QuotePath(bin);
        return
        [
            $"myide_env=$(cd {place}/.. 2>/dev/null && pwd)",
            "if [ -n \"$myide_env\" ] && [ -d \"$myide_env/conda-meta\" ]; then",
            "  for myide_conda in \"$myide_env/bin/conda\" \"$myide_env/../../bin/conda\" \"$myide_env/../../condabin/conda\" " +
            "\"$(command -v conda 2>/dev/null)\" \"$HOME/miniconda3/bin/conda\" \"$HOME/anaconda3/bin/conda\" \"$HOME/miniforge3/bin/conda\"; do",
            "    if [ -f \"$myide_conda\" ] && [ -x \"$myide_conda\" ]; then",
            "      eval \"$(\"$myide_conda\" shell.bash hook 2>/dev/null)\" && conda activate \"$myide_env\"",
            "      break",
            "    fi",
            "  done",
            "  case \":$PATH:\" in *\":$myide_env/bin:\"*) ;; *) export PATH=\"$myide_env/bin:$PATH\" ;; esac",
            "fi",
            "unset myide_env myide_conda"
        ];
    }

    // The value of an environment variable for WSL: an absolute path of this computer that exists,
    // or a list of such with ";" between, is given as the paths there (with ":" between); any other
    // value as it is.
    public static string ValueForWsl(string value)
    {
        try
        {
            var parts = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 0 && parts.All(part => part.Trim('"') is var path && path.Length >= 3 && path[1] == ':' &&
                    Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path))))
                return string.Join(':', parts.Select(part => ToWsl(part.Trim('"'))));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            // Not a path.
        }
        return value;
    }

    // The go or the pythons the PATH of a login shell of the distribution leads to, in its order,
    // and for go where it is usually put besides. distribution empty: the default one.
    public static List<string> FindInWsl(string distribution, bool go) =>
        [.. LinesFromWsl(distribution, !go,
                go ? "which -a go; ls /usr/local/go/bin/go ~/go/bin/go ~/sdk/go*/bin/go /snap/bin/go"
                   : "which -a python python3; ls ~/miniconda3/bin/python ~/anaconda3/bin/python ~/miniforge3/bin/python " +
                     "~/.pyenv/shims/python /usr/local/bin/python /usr/local/bin/python3")
            .Where(line => line.StartsWith('/') && !line.StartsWith("/mnt/", StringComparison.Ordinal)).Distinct()];

    // The environments "conda env list" names in the distribution, with the directory of each;
    // empty where there is no conda. One without a name is called by its directory.
    // Asked once for a distribution while the program runs; refresh: asked again.
    public static List<(string Name, string Directory)> CondaEnvironments(string distribution, bool refresh = false)
    {
        lock (CondaLists)
        {
            if (!refresh && CondaLists.TryGetValue(distribution, out var known))
                return [.. known];
        }
        var listed = ListCondaEnvironments(distribution);
        lock (CondaLists)
            CondaLists[distribution] = listed;
        return [.. listed];
    }

    public static bool CondaEnvironmentsKnown(string distribution)
    {
        lock (CondaLists)
            return CondaLists.ContainsKey(distribution);
    }

    private static readonly Dictionary<string, List<(string Name, string Directory)>> CondaLists = new(StringComparer.OrdinalIgnoreCase);

    private static List<(string Name, string Directory)> ListCondaEnvironments(string distribution)
    {
        var found = new List<(string Name, string Directory)>();
        var lines = LinesFromWsl(distribution, true,
            "c=$(command -v conda || ls ~/miniconda3/bin/conda ~/anaconda3/bin/conda ~/miniforge3/bin/conda 2>/dev/null | head -1); " +
            "[ -n \"$c\" ] && echo '#conda-list' && \"$c\" env list");
        // What the start of the shell says comes before the mark.
        foreach (var line in lines.SkipWhile(line => line != "#conda-list").Where(line => !line.StartsWith('#')))
        {
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || !words[^1].StartsWith('/'))
                continue;
            var directory = words[^1].TrimEnd('/');
            found.Add((words.Length > 1 && words[0] != "*" ? words[0] : directory, directory));
        }
        return found;
    }

    // What a command prints in a login shell of the distribution, line by line. interactive: with
    // .bashrc, where conda and pyenv put themselves on the PATH.
    private static List<string> LinesFromWsl(string distribution, bool interactive, string command)
    {
        try
        {
            var start = new ProcessStartInfo("wsl.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            if (distribution.Length > 0)
            {
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(distribution);
            }
            foreach (var word in new[]
                     {
                         "-e", "bash", interactive ? "-lic" : "-lc", command
                     })
                start.ArgumentList.Add(word);
            using var process = Process.Start(start);
            if (process is null)
                return [];
            var reading = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20000))
            {
                process.Kill(true);
                return [];
            }
            return [.. reading.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException
            or AggregateException)
        {
            return [];
        }
    }

    // The distributions of WSL on this computer, the default first; empty without WSL.
    public static List<string> Distributions()
    {
        try
        {
            var start = new ProcessStartInfo("wsl.exe", "--list --quiet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.Unicode
            };
            using var process = Process.Start(start);
            if (process is null)
                return [];
            var reading = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                return [];
            }
            return [.. reading.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(name => name.Trim('\0', '\uFEFF')).Where(name => name.Length > 0)];
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException
            or AggregateException)
        {
            return [];
        }
    }
}
