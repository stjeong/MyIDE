using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyIDE;

// The Go a project is built with where it runs: its version ("go1.26.0") and what it builds for.
// ModCache: the module cache of this computer (GOMODCACHE); null for where Go has it by default.
internal sealed record GoTarget(string Version, string Os, string Arch, string? ModCache = null)
{
    // Where the toolchain of that version is in the module cache, which is where "go" itself puts
    // one it downloads, as the module golang.org/toolchain whose versions are all "v0.0.1-go...";
    // only the packages that were looked into are there when this program made it.
    public string SourceRoot => Path.Combine(ModCache ?? GoStandardLibrary.DefaultModCache,
        "golang.org", $"toolchain@v0.0.1-{Version}.{Os}-{Arch}", "src");
}

// The source of the packages that come with Go, for "Go to Definition": kept by package in the
// module cache, and fetched from the repository of Go the first time a package is looked into.
internal static partial class GoStandardLibrary
{
    private const string Api = "https://api.github.com/repos/golang/go/";
    private const string Raw = "https://raw.githubusercontent.com/golang/go/";

    [GeneratedRegex(@"[\\/]golang\.org[\\/]toolchain@v0\.0\.1-(?<version>go[0-9][^\\/]*?)\.(?<os>[a-z0-9]+)-(?<arch>[a-z0-9]+)[\\/]src[\\/]", RegexOptions.IgnoreCase)]
    private static partial Regex CachedFile();

    [GeneratedRegex(@"^go1(\.\d+){1,2}((rc|beta)\d+)?$")]
    private static partial Regex ReleaseName();

    [GeneratedRegex(@"^//go:build[ \t]+(.+)$", RegexOptions.Multiline)]
    private static partial Regex BuildLine();

    private static readonly string[] KnownOs =
    [
        "aix", "android", "darwin", "dragonfly", "freebsd", "hurd", "illumos", "ios", "js", "linux", "nacl", "netbsd",
        "openbsd", "plan9", "solaris", "wasip1", "windows", "zos"
    ];

    private static readonly string[] KnownArch =
    [
        "386", "amd64", "arm", "arm64", "loong64", "mips", "mips64", "mips64le", "mipsle", "ppc64", "ppc64le", "riscv64",
        "s390x", "sparc64", "wasm"
    ];

    private static readonly string[] UnixOs =
        ["aix", "android", "darwin", "dragonfly", "freebsd", "hurd", "illumos", "ios", "linux", "netbsd", "openbsd", "solaris"];

    private static readonly object Fetching = new();
    private static readonly HashSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, GoTarget?> Detected = new(StringComparer.Ordinal);

    // "net/http" comes with Go; "github.com/x/y" and "C" do not.
    public static bool IsStandard(string importPath) =>
        importPath.Length > 0 && importPath != "C" && !importPath.Split('/')[0].Contains('.') &&
        importPath.All(character => char.IsAsciiLetterOrDigit(character) || character is '/' or '_' or '-' or '.');

    // What a file of the cache was written for, by the directory it is in; null for any other file.
    public static GoTarget? TargetOf(string path) =>
        CachedFile().Match(path) is { Success: true } match
            ? new GoTarget(match.Groups["version"].Value, match.Groups["os"].Value.ToLowerInvariant(), match.Groups["arch"].Value.ToLowerInvariant(),
                path[..match.Index])
            : null;

    // The import path of the package a file of the cache belongs to: "net/http" for ...\src\net\http\status.go.
    public static string? PackageOf(string path) =>
        CachedFile().Match(path) is { Success: true } match && Path.GetDirectoryName(path) is { } directory &&
        directory.Length >= match.Index + match.Length
            ? directory[(match.Index + match.Length)..].Replace('\\', '/')
            : null;

    // The Go files of a package that are compiled for the target, fetching the package (with those
    // below the same first name, as "net" for "net/http") when the cache does not have it yet.
    // Empty when the package has no such files; an exception tells why it could not be fetched.
    public static IReadOnlyList<string> Files(GoTarget target, string importPath, Action<string> report, CancellationToken token)
    {
        if (!IsStandard(importPath))
            return [];
        var top = importPath.Split('/')[0];
        var root = target.SourceRoot;
        lock (Fetching)
        {
            // What Go does not have is not asked for again.
            if (Missing.Contains(root + "|" + top))
                return [];
            if (!Directory.Exists(Path.Combine(root, top)))
                Fetch(target, top, report, token);
        }
        var directory = Path.Combine(root, importPath.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory))
            return [];
        return [.. Directory.EnumerateFiles(directory, "*.go").Where(file => Builds(file, target))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)];
    }

    // Whether "go build" takes the file for the target: by the end of its name (_windows, _amd64,
    // _linux_arm64) and by its "//go:build" line. Tests are left out.
    public static bool Builds(string file, GoTarget target)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        if (name.EndsWith("_test", StringComparison.OrdinalIgnoreCase) || name.StartsWith('_') || name.StartsWith('.'))
            return false;
        var parts = name.Split('_');
        if (parts.Length >= 3 && KnownOs.Contains(parts[^2]) && KnownArch.Contains(parts[^1]))
        {
            if (parts[^2] != target.Os || parts[^1] != target.Arch)
                return false;
        }
        else if (parts.Length >= 2 && (KnownOs.Contains(parts[^1]) && parts[^1] != target.Os ||
                                       KnownArch.Contains(parts[^1]) && parts[^1] != target.Arch))
            return false;

        try
        {
            // The line is above the package clause, which the first 4000 characters reach.
            using var reader = new StreamReader(file);
            var buffer = new char[4000];
            var head = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
            var package = Regex.Match(head, @"^package[ \t]+\w+", RegexOptions.Multiline);
            var constraint = BuildLine().Match(package.Success ? head[..package.Index] : head);
            return !constraint.Success || Satisfies(constraint.Groups[1].Value.Trim(), target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A "//go:build" expression: names with !, &&, || and parentheses.
    private static bool Satisfies(string expression, GoTarget target)
    {
        var at = 0;
        try
        {
            var value = Or();
            return at >= expression.Length ? value : true;
        }
        catch (FormatException)
        {
            // Not understood: the file is not left out for it.
            return true;
        }

        void Skip()
        {
            while (at < expression.Length && char.IsWhiteSpace(expression[at]))
                at++;
        }

        bool Or()
        {
            var value = And();
            for (Skip(); at + 1 < expression.Length && expression[at] == '|' && expression[at + 1] == '|'; Skip())
            {
                at += 2;
                value = And() || value;
            }
            return value;
        }

        bool And()
        {
            var value = Not();
            for (Skip(); at + 1 < expression.Length && expression[at] == '&' && expression[at + 1] == '&'; Skip())
            {
                at += 2;
                value = Not() && value;
            }
            return value;
        }

        bool Not()
        {
            Skip();
            if (at >= expression.Length)
                throw new FormatException();
            if (expression[at] == '!')
            {
                at++;
                return !Not();
            }
            if (expression[at] == '(')
            {
                at++;
                var value = Or();
                Skip();
                if (at >= expression.Length || expression[at] != ')')
                    throw new FormatException();
                at++;
                return value;
            }
            var start = at;
            while (at < expression.Length && (char.IsLetterOrDigit(expression[at]) || expression[at] is '_' or '.'))
                at++;
            if (at == start)
                throw new FormatException();
            var tag = expression[start..at];
            return tag == target.Os || tag == target.Arch || tag == "gc" ||
                   tag == "unix" && UnixOs.Contains(target.Os) ||
                   tag == "linux" && target.Os == "android" || tag == "darwin" && target.Os == "ios" ||
                   tag == "solaris" && target.Os == "illumos" ||
                   tag.StartsWith("go1.", StringComparison.Ordinal) ||
                   // What a build has unless it is told otherwise.
                   tag == "cgo" && target.Os is "windows" or "linux" or "darwin" && target.Arch is "amd64" or "arm64";
        }
    }

    // Downloads src/<top> of the release, every file below it, into the cache. The directory gets
    // its name only when all of it is there, so a part of a package is never taken for the package.
    private static void Fetch(GoTarget target, string top, Action<string> report, CancellationToken token)
    {
        if (!ReleaseName().IsMatch(target.Version))
            throw new InvalidDataException($"{target.Version}: 릴리스 버전이 아니라서 표준 패키지 소스를 내려받을 수 없습니다.");
        // "go1.21.0" was the first to be tagged with ".0"; those before are "go1.20".
        var tag = target.Version;
        var root = target.SourceRoot;
        var temporary = Path.Combine(root, $".{top}.{Guid.NewGuid():N}.tmp");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");
        try
        {
            report($"Go {tag[2..]} · {top} 패키지 소스를 확인하는 중…");
            string? tree = null;
            using (var listing = JsonDocument.Parse(Get(Api + $"contents/src?ref={Uri.EscapeDataString(tag)}")))
            {
                foreach (var entry in listing.RootElement.EnumerateArray())
                {
                    if (entry.GetProperty("name").GetString() == top && entry.GetProperty("type").GetString() == "dir")
                        tree = entry.GetProperty("sha").GetString();
                }
            }
            if (tree is null || !tree.All(char.IsAsciiHexDigit))
            {
                Missing.Add(root + "|" + top);
                throw new InvalidDataException($"Go {tag[2..]}의 표준 패키지에 {top}이(가) 없습니다.");
            }

            var files = new List<string>();
            using (var listing = JsonDocument.Parse(Get(Api + $"git/trees/{tree}?recursive=1")))
            {
                foreach (var entry in listing.RootElement.GetProperty("tree").EnumerateArray())
                {
                    if (entry.GetProperty("type").GetString() == "blob" && entry.GetProperty("path").GetString() is { } path)
                        files.Add(path);
                }
            }
            // The names come from the site: only those that stay below the directory are taken.
            files.RemoveAll(path => path.Split('/').Any(part => part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0));

            Directory.CreateDirectory(temporary);
            var done = 0;
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 12, CancellationToken = token }, path =>
            {
                var address = Raw + Uri.EscapeDataString(tag) + "/src/" + top + "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
                using var response = client.Send(new HttpRequestMessage(HttpMethod.Get, address), HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                var file = Path.Combine(temporary, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using (var source = response.Content.ReadAsStream(token))
                using (var written = File.Create(file))
                    source.CopyTo(written);
                var count = Interlocked.Increment(ref done);
                if (count % 20 == 0 || count == files.Count)
                    report($"Go {tag[2..]} · {top} 패키지 소스를 내려받는 중… {count} / {files.Count}");
            });
            token.ThrowIfCancellationRequested();
            Directory.Move(temporary, Path.Combine(root, top));
        }
        catch (AggregateException error) when (error.InnerException is not null)
        {
            throw error.InnerException is OperationCanceledException ? error.InnerException
                : new IOException($"{top} 패키지 소스를 내려받지 못했습니다: {error.InnerException.Message}", error.InnerException);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || error is TaskCanceledException && !token.IsCancellationRequested)
        {
            throw new IOException($"{top} 패키지 소스를 내려받지 못했습니다: {error.Message}", error);
        }
        finally
        {
            try
            {
                if (Directory.Exists(temporary))
                    Directory.Delete(temporary, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        string Get(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = client.Send(request, token);
            if ((int)response.StatusCode is 403 or 429)
                throw new HttpRequestException("GitHub의 요청 한도를 넘었습니다. 잠시 뒤에 다시 시도하세요.");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new HttpRequestException($"GitHub에 {tag} 태그의 소스가 없습니다.");
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(response.Content.ReadAsStream(token), Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    // %USERPROFILE%\go\pkg\mod: where the module cache is unless GOMODCACHE or GOPATH says otherwise.
    public static string DefaultModCache =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "go", "pkg", "mod");

    // The module cache of this computer: what a go of this computer says it is ("go env GOMODCACHE",
    // which knows "go env -w" too), and without one what the variables GOMODCACHE and GOPATH say.
    // variables: those of the run configuration, which come before those of this program.
    public static string? LocalModCache(string go, IReadOnlyList<KeyValuePair<string, string>> variables)
    {
        var start = new ProcessStartInfo(go, "env GOMODCACHE");
        foreach (var (name, value) in variables)
            start.Environment[name] = value;
        if (Ask(start).LastOrDefault() is { } said && Usable(said))
            return said;
        string? Variable(string name) =>
            variables.LastOrDefault(pair => pair.Key == name).Value is { Length: > 0 } own ? own : Environment.GetEnvironmentVariable(name);
        if (Variable("GOMODCACHE") is { } cache && Usable(cache))
            return cache;
        // The first directory of GOPATH holds pkg\mod.
        return Variable("GOPATH")?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() is { } first && Usable(first) ? Path.Combine(first, "pkg", "mod") : null;
    }

    private static bool Usable(string directory)
    {
        try
        {
            return directory.Length >= 3 && Path.IsPathFullyQualified(directory) && directory.IndexOfAny(Path.GetInvalidPathChars()) < 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // What "go env GOVERSION GOOS GOARCH" says where the project runs. start: the command, made by
    // the caller for this computer, WSL or SSH. key: what the answer depends on; asked once for it.
    // A go of this computer is asked for GOMODCACHE as a fourth line; modCache: asked for it where
    // the go is not of this computer, as the cache is kept here.
    public static GoTarget? Detect(string key, Func<ProcessStartInfo> start, Func<string?> modCache)
    {
        lock (Detected)
        {
            if (Detected.TryGetValue(key, out var known) && known is not null)
                return known;
        }
        GoTarget? target = null;
        // A login shell may say things of its own first: the lines are the last ones.
        var lines = Ask(start());
        for (var index = lines.Length - 3; index >= 0 && target is null; index--)
        {
            if (lines[index].StartsWith("go1", StringComparison.Ordinal) && KnownOs.Contains(lines[index + 1]) &&
                KnownArch.Contains(lines[index + 2]))
                target = new GoTarget(lines[index].Split(' ')[0], lines[index + 1], lines[index + 2],
                    index + 3 < lines.Length && Usable(lines[index + 3]) ? lines[index + 3] : modCache());
        }
        lock (Detected)
            Detected[key] = target;
        return target;
    }

    // What a command prints, line by line; nothing when it could not be run or did not end.
    private static string[] Ask(ProcessStartInfo command)
    {
        try
        {
            command.UseShellExecute = false;
            command.CreateNoWindow = true;
            command.RedirectStandardOutput = true;
            command.RedirectStandardError = true;
            command.RedirectStandardInput = true;
            command.StandardOutputEncoding = Encoding.UTF8;
            using var process = Process.Start(command);
            if (process is not null)
            {
                process.StandardInput.Close();
                var reading = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000))
                    process.Kill(true);
                else
                    return reading.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException
            or AggregateException)
        {
            Trace.TraceWarning("Could not ask go: {0}", error.Message);
        }
        return [];
    }
}
