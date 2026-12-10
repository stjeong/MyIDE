using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

// What a Python version knows: its keywords, built-in names and standard modules. For an installed
// interpreter these are asked of the interpreter itself, so they are exact for its version.
// Interpreter: the program that answers questions about module members.
// Detected: false for the built-in description of the latest version.
internal sealed record PythonLanguage(int Major, int Minor, HashSet<string> Keywords, HashSet<string> SoftKeywords,
    string[] Builtins, string[] Modules, string Interpreter, bool Detected)
{
    private sealed record Answer(int[]? Version, string[]? Keywords, string[]? Soft, string[]? Builtins, string[]? Modules);

    // Runs on Python 2 as well, where there is no builtins module and no list of soft keywords.
    private const string DescribeScript = """
        import sys, json, keyword
        try:
            import builtins
        except ImportError:
            import __builtin__ as builtins
        print(json.dumps({
            "Version": list(sys.version_info[:2]),
            "Keywords": list(keyword.kwlist),
            "Soft": list(getattr(keyword, "softkwlist", [])),
            "Builtins": dir(builtins),
            "Modules": sorted(getattr(sys, "stdlib_module_names", []))}))
        """;

    // Only standard modules and built-in objects are looked at: importing anything else could run
    // the project's own code. A few standard modules do something visible when imported.
    private const string MembersScript = """
        import sys, json, importlib
        try:
            import builtins
        except ImportError:
            import __builtin__ as builtins
        names = sys.argv[1].split(".")
        blocked = ("antigravity", "this", "__hello__", "__phello__", "idlelib", "turtledemo", "__main__")
        result = []
        target = None
        if names[0] in getattr(sys, "stdlib_module_names", ()) and names[0] not in blocked:
            target = importlib.import_module(names[0])
        elif hasattr(builtins, names[0]):
            target = getattr(builtins, names[0])
        if target is not None:
            for index, name in enumerate(names[1:]):
                try:
                    target = getattr(target, name)
                except AttributeError:
                    target = importlib.import_module(".".join(names[:index + 2]))
            result = dir(target)
        print(json.dumps(result))
        """;

    private static readonly ConcurrentDictionary<string, Task<PythonLanguage?>> Described = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string, string), Task<string[]>> Members = new();

    // Python 3.15: assumed while no run configuration says which interpreter the project uses.
    public static PythonLanguage Latest { get; } = new(3, 15,
        [
            "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
            "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
            "not", "or", "pass", "raise", "return", "try", "while", "with", "yield"
        ],
        ["_", "case", "match", "type", "lazy"],
        [
            "abs", "aiter", "all", "anext", "any", "ascii", "bin", "bool", "breakpoint", "bytearray", "bytes", "callable",
            "chr", "classmethod", "compile", "complex", "delattr", "dict", "dir", "divmod", "enumerate", "eval", "exec",
            "filter", "float", "format", "frozenset", "getattr", "globals", "hasattr", "hash", "help", "hex", "id", "input",
            "int", "isinstance", "issubclass", "iter", "len", "list", "locals", "map", "max", "memoryview", "min", "next",
            "object", "oct", "open", "ord", "pow", "print", "property", "range", "repr", "reversed", "round", "set",
            "setattr", "slice", "sorted", "staticmethod", "str", "sum", "super", "tuple", "type", "vars", "zip",
            "__import__", "__name__", "__file__", "__doc__", "Ellipsis", "NotImplemented",
            "ArithmeticError", "AssertionError", "AttributeError", "BaseException", "BaseExceptionGroup", "BlockingIOError",
            "BrokenPipeError", "BufferError", "BytesWarning", "ChildProcessError", "ConnectionAbortedError",
            "ConnectionError", "ConnectionRefusedError", "ConnectionResetError", "DeprecationWarning", "EOFError",
            "EncodingWarning", "EnvironmentError", "Exception", "ExceptionGroup", "FileExistsError", "FileNotFoundError",
            "FloatingPointError", "FutureWarning", "GeneratorExit", "IOError", "ImportError", "ImportWarning",
            "IndentationError", "IndexError", "InterruptedError", "IsADirectoryError", "KeyError", "KeyboardInterrupt",
            "LookupError", "MemoryError", "ModuleNotFoundError", "NameError", "NotADirectoryError", "NotImplementedError",
            "OSError", "OverflowError", "PendingDeprecationWarning", "PermissionError", "ProcessLookupError",
            "PythonFinalizationError", "RecursionError", "ReferenceError", "ResourceWarning", "RuntimeError",
            "RuntimeWarning", "StopAsyncIteration", "StopIteration", "SyntaxError", "SyntaxWarning", "SystemError",
            "SystemExit", "TabError", "TimeoutError", "TypeError", "UnboundLocalError", "UnicodeDecodeError",
            "UnicodeEncodeError", "UnicodeError", "UnicodeTranslateError", "UnicodeWarning", "UserWarning", "ValueError",
            "Warning", "ZeroDivisionError"
        ],
        [
            "abc", "argparse", "array", "ast", "asyncio", "base64", "bisect", "builtins", "calendar", "collections",
            "concurrent", "configparser", "contextlib", "copy", "csv", "ctypes", "dataclasses", "datetime", "decimal",
            "difflib", "enum", "errno", "fnmatch", "fractions", "functools", "gc", "getpass", "glob", "gzip", "hashlib",
            "heapq", "hmac", "html", "http", "importlib", "inspect", "io", "ipaddress", "itertools", "json", "logging",
            "math", "mimetypes", "multiprocessing", "operator", "os", "pathlib", "pickle", "platform", "pprint", "queue",
            "random", "re", "secrets", "select", "shlex", "shutil", "signal", "socket", "sqlite3", "ssl", "stat",
            "statistics", "string", "struct", "subprocess", "sys", "tempfile", "textwrap", "threading", "time", "timeit",
            "tkinter", "tomllib", "traceback", "types", "typing", "unittest", "urllib", "uuid", "venv", "warnings",
            "weakref", "xml", "zipfile", "zlib", "zoneinfo"
        ],
        "python", false);

    public string VersionText => $"{Major}.{Minor}";

    // The description of the interpreter's own version; the latest version when it cannot be asked.
    public static async Task<PythonLanguage> ForInterpreterAsync(string interpreter)
    {
        var task = Described.GetOrAdd(interpreter, DescribeAsync);
        var language = await task;
        // Not remembered: the interpreter may be installed or repaired later.
        if (language is null)
            Described.TryRemove(new KeyValuePair<string, Task<PythonLanguage?>>(interpreter, task));
        return language ?? Latest with { Interpreter = interpreter };
    }

    private static async Task<PythonLanguage?> DescribeAsync(string interpreter)
    {
        try
        {
            if (await RunAsync(interpreter, DescribeScript, null) is not { } output ||
                JsonSerializer.Deserialize<Answer>(output) is not { Version.Length: 2, Keywords.Length: > 0 } answer)
                return null;
            return new PythonLanguage(answer.Version[0], answer.Version[1], [.. answer.Keywords], [.. answer.Soft ?? []],
                answer.Builtins ?? [], answer.Modules is { Length: > 0 } modules ? modules : Latest.Modules, interpreter, true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The names dir() gives for a dotted name such as "os.path" or "str"; empty when it is not
    // something that may be looked at, or the interpreter cannot be asked.
    public Task<string[]> MembersAsync(string name) => Members.GetOrAdd((Interpreter.ToLowerInvariant(), name), async _ =>
    {
        try
        {
            return await RunAsync(Interpreter, MembersScript, name) is { } output
                ? JsonSerializer.Deserialize<string[]>(output) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    });

    private static async Task<string?> RunAsync(string interpreter, string script, string? argument)
    {
        var start = new ProcessStartInfo(interpreter)
        {
            // Somewhere ordinary users cannot write: the current directory is on the module search path.
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Environment variables and the user's site directory are ignored, so nothing of theirs is imported.
        foreach (var value in new[] { "-E", "-s", "-c", script })
            start.ArgumentList.Add(value);
        if (argument is not null)
            start.ArgumentList.Add(argument);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            try
            {
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await errors;
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? output : null;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            Trace.TraceWarning("Could not run {0}: {1}", interpreter, error.Message);
            return null;
        }
    }
}
