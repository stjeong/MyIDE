using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MyIDE;

// A debugged run of a program, whatever its language.
internal interface IDebugSession
{
    bool IsStopped { get; }

    // reason (break, pause or exception), error text of an exception, frames from the innermost out
    event Action<string, string?, IReadOnlyList<DebugFrame>>? Stopped;
    event Action? Resumed;
    event Action? Ended;
    // The program could not be started, with the reason.
    event Action<string>? Failed;

    // console: the window the program runs in. Events are raised on the thread that calls this.
    void Attach(Process console);
    // command: continue, step (into), next (over) or return (out).
    void Resume(string command);
    void Pause();
    void Stop();
    // What is below a variable of the frame: the fields of an object, the elements of an array.
    Task<IReadOnlyList<DebugVariable>> ChildrenAsync(DebugVariable variable, DebugFrame frame);
    // The value of an expression in the frame, under the name of the expression. A value in
    // "<" and ">" says why there is none; an empty one that nothing could be asked.
    Task<DebugVariable> EvaluateAsync(string expression, DebugFrame frame);
    // Gives the variable the value, written as an expression of the language of the program. The
    // variable as it is afterwards, or why it could not be changed.
    Task<(DebugVariable? Changed, string? Error)> SetValueAsync(DebugVariable variable, DebugFrame frame, string value);
}

// One debugged run through a debugger that speaks the Debug Adapter Protocol over a port.
// Go, through Delve: "dlv dap" runs in the console window, builds and runs the program.
// .NET, through netcoredbg: it runs unseen, and what the program writes comes here as events.
internal sealed class DapDebugger : IDebugSession
{
    private const int MaxFramesWithVariables = 20;

    private object launch;
    // netcoredbg is spoken to through its standard input and output: where it listens on a port
    // instead, it ends as soon as a request is not there yet when it reads.
    private bool piped;

    // Where the program runs elsewhere, as in WSL: the names of files there, of those here, and back.
    public Func<string, string> ToRemote { get; set; } = path => path;
    public Func<string, string> ToLocal { get; set; } = path => path;
    // The process to attach to, once it has a .NET runtime; null from it when there will be none.
    private Func<CancellationToken, Task<int?>>? target;
    private readonly CancellationTokenSource cancel = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> waiting = [];
    private readonly StringBuilder output = new();
    private TcpClient? client;
    private Process? host;
    private Stream? stream;
    private int sequence;
    private int thread = 1;
    private bool ended, configured;
    private readonly string adapter;
    // netcoredbg starts the program at "configurationDone" and has to know the launch by then, while
    // it says "initialized" before it is asked to launch; dlv says it when the program is built.
    private readonly TaskCompletionSource? launched;

    private DapDebugger(string adapter, object launch)
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        this.adapter = adapter;
        this.launch = launch;
        launched = adapter == "coreclr" ? new TaskCompletionSource() : null;
    }

    // program: a Go file or the directory of a package. binary: where the debugged build goes.
    // buildFlags: what "go build" is given besides, as on a command line.
    public static DapDebugger Go(string program, string[] arguments, string directory, IDictionary<string, string> environment,
        string binary, string buildFlags = "") => new("go", new
    {
        request = "launch", mode = "debug", program, args = arguments, cwd = directory, env = environment, output = binary,
        buildFlags, stopOnEntry = false
    });

    // program: the .dll of a .NET program, which dotnet runs, or an executable.
    public static DapDebugger DotNet(string program, string[] arguments, string directory, IDictionary<string, string> environment,
        bool piped = false) =>
        new("coreclr", new
        {
            request = "launch", program, args = arguments, cwd = directory, env = environment, stopAtEntry = false,
            justMyCode = true
        }) { piped = piped };

    // For a program that is not .NET itself but loads it, or starts the process that does, such as
    // IIS Express: netcoredbg cannot start that, only attach to the process that has the runtime.
    public static DapDebugger DotNetAttach(Func<CancellationToken, Task<int?>> target) =>
        new("coreclr", new { request = "attach" }) { piped = true, target = target };

    // What the program wrote, where the debugger passes it on: the text and whether it is an error.
    public event Action<string, bool>? Output;

    // What dlv is told to listen on.
    public int Port { get; }

    public bool IsStopped { get; private set; }

    public event Action<string, string?, IReadOnlyList<DebugFrame>>? Stopped;
    public event Action? Resumed;
    public event Action? Ended;
    public event Action<string>? Failed;

    private sealed class DapException(string message) : Exception(message);

    public async void Attach(Process console)
    {
        host = console;
        try
        {
            var command = "launch";
            if (target is not null)
            {
                if (await target(cancel.Token) is not { } process)
                {
                    Failed?.Invoke("프로그램이 .NET 런타임을 로드하지 않고 끝났습니다.");
                    return;
                }
                command = "attach";
                launch = new { request = "attach", processId = process };
            }
            // dlv takes a moment to listen.
            for (var attempt = 0; client is null && !piped; attempt++)
            {
                cancel.Token.ThrowIfCancellationRequested();
                if (console.HasExited || attempt > 100)
                    return;
                var candidate = new TcpClient();
                try
                {
                    await candidate.ConnectAsync(IPAddress.Loopback, Port, cancel.Token);
                    client = candidate;
                }
                catch (SocketException)
                {
                    candidate.Dispose();
                    await Task.Delay(150, cancel.Token);
                }
            }
            stream = piped ? console.StandardInput.BaseStream : client!.GetStream();
            var reading = ReadAsync(piped ? console.StandardOutput.BaseStream : stream);
            await RequestAsync("initialize", new
            {
                clientID = "myide", adapterID = adapter, linesStartAt1 = true, columnsStartAt1 = true, pathFormat = "path"
            });
            try
            {
                // Answered once the program is built, which is also when breakpoints are asked for.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await RequestAsync(command, launch);
                        break;
                    }
                    catch (DapException) when (target is not null && attempt < 5)
                    {
                        // The runtime is there but not far enough yet.
                        await Task.Delay(500, cancel.Token);
                    }
                }
                launched?.TrySetResult();
            }
            catch (DapException error)
            {
                var details = output.ToString().Trim();
                Failed?.Invoke(details.Length == 0 ? error.Message : $"{error.Message}\n\n{details}");
                return;
            }
            await reading;
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException or ObjectDisposedException or DapException)
        {
            Trace.TraceInformation("Debug session ended: {0}", error.Message);
        }
        finally
        {
            End();
        }
    }

    private async Task ReadAsync(Stream source)
    {
        var header = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            header.Clear();
            // Header lines, then an empty line, then as many bytes as Content-Length says.
            while (header.Count < 4 || header[^4] != 13 || header[^3] != 10 || header[^2] != 13 || header[^1] != 10)
            {
                if (await source.ReadAsync(one, cancel.Token) == 0)
                    return;
                header.Add(one[0]);
            }
            var length = 0;
            foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split((char)10))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line[15..].Trim());
            }
            var body = new byte[length];
            await source.ReadExactlyAsync(body, cancel.Token);
            using var message = JsonDocument.Parse(body);
            var root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "response":
                    if (waiting.Remove(root.GetProperty("request_seq").GetInt32(), out var answer))
                    {
                        if (root.GetProperty("success").GetBoolean())
                            answer.TrySetResult(root.TryGetProperty("body", out var content) ? content.Clone() : default);
                        else
                            answer.TrySetException(new DapException(ErrorOf(root)));
                    }
                    break;
                case "event":
                    Handle(root.GetProperty("event").GetString(), root.TryGetProperty("body", out var data) ? data.Clone() : default);
                    break;
            }
        }
    }

    private static string ErrorOf(JsonElement response)
    {
        if (response.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("error", out var error) && error.TryGetProperty("format", out var format))
            return format.GetString() ?? "";
        return response.TryGetProperty("message", out var message) ? message.GetString() ?? "" : "";
    }

    private void Handle(string? name, JsonElement body)
    {
        switch (name)
        {
            case "initialized":
                _ = ConfigureAsync();
                break;
            case "stopped":
                if (body.TryGetProperty("threadId", out var id) && id.GetInt32() > 0)
                    thread = id.GetInt32();
                var reason = body.TryGetProperty("reason", out var why) ? why.GetString() ?? "" : "";
                var text = body.TryGetProperty("text", out var said) ? said.GetString()
                    : body.TryGetProperty("description", out var described) ? described.GetString() : null;
                _ = ReportStopAsync(reason, text);
                break;
            case "output":
                if (adapter == "coreclr")
                {
                    if (body.TryGetProperty("output", out var written) && written.GetString() is { Length: > 0 } words)
                    {
                        var kind = body.TryGetProperty("category", out var sort) ? sort.GetString() : "";
                        if (kind is "stdout" or "stderr")
                            Output?.Invoke(words, kind == "stderr");
                        else if (output.Length < 20000)
                            output.Append(words);
                    }
                    break;
                }
                // What dlv itself says, such as the errors of the build; the program writes to the console.
                if (output.Length < 20000 && body.TryGetProperty("output", out var line) &&
                    (!body.TryGetProperty("category", out var category) || category.GetString() != "stdout"))
                    output.Append(line.GetString());
                break;
            case "terminated":
                _ = DisconnectAsync();
                break;
        }
    }

    private async Task ConfigureAsync()
    {
        try
        {
            if (launched is not null)
                await launched.Task.WaitAsync(cancel.Token);
            foreach (var (file, breakpoints) in Breakpoints.All.ToArray())
                await SendBreakpointsAsync(file, breakpoints);
            Breakpoints.Changed += BreakpointsChanged;
            configured = true;
            await RequestAsync("configurationDone", new { });
        }
        catch (DapException error) when (launched is not null && !ended)
        {
            // The program could not be started: not a .NET program, or its runtime is missing.
            var details = output.ToString().Trim();
            Failed?.Invoke(details.Length == 0 ? error.Message : $"{error.Message}\n\n{details}");
            _ = DisconnectAsync();
        }
        catch (Exception error) when (error is DapException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Trace.TraceWarning("Could not configure the debugger: {0}", error.Message);
        }
    }

    private async void BreakpointsChanged(string file)
    {
        try
        {
            await SendBreakpointsAsync(file, Breakpoints.Of(file));
        }
        catch (Exception error) when (error is DapException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Trace.TraceWarning("Could not set the breakpoints: {0}", error.Message);
        }
    }

    private Task SendBreakpointsAsync(string file, IEnumerable<Breakpoint> breakpoints) => RequestAsync("setBreakpoints", new
    {
        source = new { path = ToRemote(file) },
        breakpoints = breakpoints.Where(item => !item.Disabled).Select(item => new Dictionary<string, object?>
        {
            ["line"] = item.Line, ["condition"] = item.Condition ?? ""
        }).ToArray()
    });

    private async Task ReportStopAsync(string reason, string? text)
    {
        try
        {
            if (reason == "exception" && adapter == "coreclr")
            {
                // What the exception itself says, where the debugger can tell.
                try
                {
                    var info = await RequestAsync("exceptionInfo", new { threadId = thread });
                    var kind = info.TryGetProperty("exceptionId", out var id) ? id.GetString() ?? "" : "";
                    var said = info.TryGetProperty("description", out var description) ? description.GetString() ?? "" : "";
                    if (said.Length == 0 && info.TryGetProperty("details", out var details) &&
                        details.TryGetProperty("message", out var message))
                        said = message.GetString() ?? "";
                    if (kind.Length > 0 || said.Length > 0)
                        text = kind.Length > 0 && said.Length > 0 ? $"{kind}: {said}" : kind + said;
                }
                catch (Exception error) when (error is DapException or KeyNotFoundException or InvalidOperationException)
                {
                    // The text of the stop stays.
                }
            }
            var trace = await RequestAsync("stackTrace", new { threadId = thread, startFrame = 0, levels = 50 });
            var frames = new List<DebugFrame>();
            foreach (var frame in trace.GetProperty("stackFrames").EnumerateArray())
            {
                var variables = new List<DebugVariable>();
                if (frames.Count < MaxFramesWithVariables)
                {
                    // A frame whose variables cannot be read is still where the program stopped:
                    // netcoredbg gives a scope without variables the number 0, and fails when asked for it.
                    try
                    {
                        var scopes = await RequestAsync("scopes", new { frameId = frame.GetProperty("id").GetInt32() });
                        foreach (var scope in scopes.GetProperty("scopes").EnumerateArray())
                        {
                            if (scope.TryGetProperty("name", out var scopeName) && scopeName.GetString() == "Globals")
                                continue;
                            if (!scope.TryGetProperty("variablesReference", out var number) || number.GetInt32() <= 0)
                                continue;
                            var listed = await RequestAsync("variables", new { variablesReference = number.GetInt32() });
                            variables.AddRange(listed.GetProperty("variables").EnumerateArray()
                                .Select(item => VariableOf(item) with { Container = number.GetInt32() }));
                        }
                    }
                    catch (Exception error) when (error is DapException or KeyNotFoundException or InvalidOperationException)
                    {
                        Trace.TraceWarning("Could not read the variables of a frame: {0}", error.Message);
                    }
                }
                var file = frame.TryGetProperty("source", out var source) && source.TryGetProperty("path", out var path)
                    ? path.GetString() ?? "" : "";
                frames.Add(new DebugFrame(ToLocal(file).Replace('/', Path.DirectorySeparatorChar), frame.GetProperty("line").GetInt32(),
                    frame.GetProperty("name").GetString() ?? "", variables, frame.GetProperty("id").GetInt32()));
            }
            if (ended)
                return;
            var failure = reason is "exception" or "panic" or "fatal error" or "runtime error";
            IsStopped = true;
            Stopped?.Invoke(failure ? "exception" : reason == "pause" ? "pause" : "break", failure ? text ?? reason : null, frames);
        }
        catch (Exception error) when (error is DapException or IOException or ObjectDisposedException or OperationCanceledException
            or KeyNotFoundException or InvalidOperationException)
        {
            Trace.TraceWarning("Could not read where the program stopped: {0}", error.Message);
            // Stopped it is, even if nothing can be said about where.
            if (!ended && error is DapException or KeyNotFoundException or InvalidOperationException)
            {
                var failure = reason is "exception" or "panic" or "fatal error" or "runtime error";
                IsStopped = true;
                Stopped?.Invoke(failure ? "exception" : reason == "pause" ? "pause" : "break", failure ? text ?? reason : null, []);
            }
        }
    }

    private static DebugVariable VariableOf(JsonElement item)
    {
        var reference = item.TryGetProperty("variablesReference", out var number) && number.ValueKind == JsonValueKind.Number
            ? number.GetInt32() : 0;
        return new DebugVariable(item.GetProperty("name").GetString() ?? "", item.GetProperty("value").GetString() ?? "",
            item.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "", reference, Expandable: reference > 0);
    }

    public async Task<IReadOnlyList<DebugVariable>> ChildrenAsync(DebugVariable variable, DebugFrame frame)
    {
        if (!IsStopped || ended || variable.Reference <= 0)
            return [];
        try
        {
            var listed = await RequestAsync("variables", new { variablesReference = variable.Reference });
            return [.. listed.GetProperty("variables").EnumerateArray()
                .Select(item => VariableOf(item) with { Container = variable.Reference })];
        }
        catch (Exception error) when (error is DapException or IOException or KeyNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    public async Task<(DebugVariable? Changed, string? Error)> SetValueAsync(DebugVariable variable, DebugFrame frame, string value)
    {
        if (!IsStopped || ended)
            return (null, "프로그램이 멈춰 있지 않습니다.");
        if (variable.Container <= 0)
            return (null, "바꿀 수 없는 값입니다.");
        try
        {
            var answer = await RequestAsync("setVariable",
                new { variablesReference = variable.Container, name = variable.Name, value });
            var reference = answer.TryGetProperty("variablesReference", out var number) && number.ValueKind == JsonValueKind.Number
                ? number.GetInt32() : 0;
            return (variable with
            {
                Value = answer.TryGetProperty("value", out var now) ? now.GetString() ?? value : value,
                Type = answer.TryGetProperty("type", out var type) && type.GetString() is { Length: > 0 } named ? named : variable.Type,
                Reference = reference, Expandable = reference > 0
            }, null);
        }
        catch (DapException error)
        {
            return (null, error.Message);
        }
        catch (Exception error) when (error is IOException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, "디버거가 응답하지 않습니다.");
        }
    }

    public async Task<DebugVariable> EvaluateAsync(string expression, DebugFrame frame)
    {
        if (!IsStopped || ended)
            return new DebugVariable(expression, "", "");
        try
        {
            var answer = await RequestAsync("evaluate", new { expression, frameId = frame.Id, context = "watch" });
            var reference = answer.TryGetProperty("variablesReference", out var number) && number.ValueKind == JsonValueKind.Number
                ? number.GetInt32() : 0;
            return new DebugVariable(expression, answer.GetProperty("result").GetString() ?? "",
                answer.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "", reference, Expandable: reference > 0);
        }
        catch (DapException error)
        {
            return new DebugVariable(expression, $"<{error.Message}>", "");
        }
        catch (Exception error) when (error is IOException or KeyNotFoundException or InvalidOperationException)
        {
            return new DebugVariable(expression, "", "");
        }
    }

    private Task<JsonElement> RequestAsync(string command, object arguments)
    {
        if (stream is null || ended)
            return Task.FromException<JsonElement>(new IOException("The debugger is not connected."));
        var id = ++sequence;
        var answer = new TaskCompletionSource<JsonElement>();
        waiting[id] = answer;
        var body = JsonSerializer.SerializeToUtf8Bytes(new { seq = id, type = "request", command, arguments });
        var head = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        try
        {
            // One write, so two requests never mix.
            stream.Write([.. head, .. body]);
            stream.Flush();
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            waiting.Remove(id);
            return Task.FromException<JsonElement>(new IOException(error.Message));
        }
        return answer.Task;
    }

    private async void Send(string command, object arguments)
    {
        try
        {
            await RequestAsync(command, arguments);
        }
        catch (Exception error) when (error is DapException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Trace.TraceWarning("The debugger refused {0}: {1}", command, error.Message);
        }
    }

    public void Resume(string command)
    {
        if (!IsStopped || ended)
            return;
        IsStopped = false;
        Send(command switch { "next" => "next", "step" => "stepIn", "return" => "stepOut", _ => "continue" }, new { threadId = thread });
        Resumed?.Invoke();
    }

    public async void Pause()
    {
        if (IsStopped || ended || !configured)
            return;
        if (adapter == "coreclr")
        {
            // It wants a thread that exists, and none is known before the program has stopped once.
            try
            {
                var threads = await RequestAsync("threads", new { });
                if (threads.GetProperty("threads").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first)
                    thread = first.GetProperty("id").GetInt32();
            }
            catch (Exception error) when (error is DapException or IOException or ObjectDisposedException
                                              or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
            {
            }
            if (IsStopped || ended)
                return;
        }
        Send("pause", new { threadId = thread });
    }

    public void Stop() => _ = DisconnectAsync();

    // dlv ends the program and itself when it is told to; it is given a moment to answer.
    private async Task DisconnectAsync()
    {
        if (ended)
            return;
        try
        {
            if (stream is not null)
                await Task.WhenAny(RequestAsync("disconnect", new { terminateDebuggee = true }), Task.Delay(2000));
        }
        catch (Exception error) when (error is DapException or IOException or ObjectDisposedException)
        {
            // Gone already.
        }
        End();
    }

    private void End()
    {
        if (ended)
            return;
        ended = true;
        IsStopped = false;
        Breakpoints.Changed -= BreakpointsChanged;
        cancel.Cancel();
        foreach (var answer in waiting.Values.ToArray())
            answer.TrySetException(new IOException("The debug session ended."));
        waiting.Clear();
        if (client is null)
        {
            // The debugger was never reached, so it cannot be told to end.
            try
            {
                if (host is { HasExited: false })
                    host.Kill(true);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        client?.Close();
        if (adapter == "coreclr" && host is { } unseen)
        {
            // It has no window to close, so it must not outlive the session. By its number and the
            // time it started, as the process object is given up when the session ends.
            try
            {
                var (id, started) = (unseen.Id, unseen.StartTime);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500);
                    try
                    {
                        using var left = Process.GetProcessById(id);
                        if (left.StartTime == started)
                            left.Kill(true);
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                                      or System.ComponentModel.Win32Exception)
                    {
                    }
                });
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        Ended?.Invoke();
    }
}
