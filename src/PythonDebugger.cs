using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MyIDE;

// Reference: the number a debug adapter asks for its members by; Expression: what the Python helper
// evaluates to get it. Expandable: it has members to show below it.
// Container: the number of what it is a variable of, a scope or another variable, which a debug
// adapter needs to change it.
internal sealed record DebugVariable(string Name, string Value, string Type, int Reference = 0, string? Expression = null,
    bool Expandable = false, int Container = 0)
{
    public string TypeNote => $"    ({Type})";
}

// Id: what the debugger knows the frame by.
internal sealed record DebugFrame(string File, int Line, string Name, IReadOnlyList<DebugVariable> Variables, int Id = 0)
{
    public string Display => $"{Name}  -  {Path.GetFileName(File)}:{Line}";
}

// One debugged run of a Python script. The script runs under a helper built on the bdb module of
// Python's own library, which connects back here and talks in lines of JSON.
internal sealed class PythonDebugger : IDebugSession, IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string token = Guid.NewGuid().ToString("N");
    private readonly string helper;
    private readonly CancellationTokenSource cancel = new();
    private TcpClient? client;
    private StreamWriter? writer;
    private int processId;
    private bool ended;
    // The program runs where this computer's own address is not reached, as in WSL: the helper
    // listens there, on a port that is reached from here, instead of connecting back.
    private readonly bool remote;
    private readonly int remotePort;
    private Process? host;

    // The names of files there, of those here, and back.
    public Func<string, string> ToRemote { get; set; } = path => path;
    public Func<string, string> ToLocal { get; set; } = path => path;

    public PythonDebugger(bool remote = false)
    {
        this.remote = remote;
        var directory = Path.Combine(Path.GetTempPath(), "MyIDE");
        Directory.CreateDirectory(directory);
        helper = Path.Combine(directory, "myide_debug.py");
        File.WriteAllText(helper, HelperScript, new UTF8Encoding(false));
        listener.Start(1);
        if (remote)
        {
            // A port that is free here; nothing listens on it here afterwards.
            remotePort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
        }
    }

    // What goes between the interpreter and the script on the command line.
    public string CommandPrefix => $"\"{helper}\" {((IPEndPoint)listener.LocalEndpoint).Port} ";

    // The helper, and what it is given before the script where the program runs elsewhere.
    public string Helper => helper;
    public string RemoteArgument => $"listen:{remotePort}";

    public const string TokenVariable = "MYIDE_DEBUG_TOKEN";

    public string Token => token;

    public bool IsStopped { get; private set; }

    // reason, error text of an exception, frames from the innermost out
    public event Action<string, string?, IReadOnlyList<DebugFrame>>? Stopped;
    public event Action? Resumed;
    public event Action? Ended;
    // Python reports its errors in the console; nothing fails here.
    public event Action<string>? Failed { add { } remove { } }

    // console: the window the program runs in. Events are raised on the thread that calls this.
    public async void Attach(Process console)
    {
        host = console;
        try
        {
            if (remote)
            {
                // The helper takes a moment to listen.
                for (var attempt = 0; client is null; attempt++)
                {
                    if (console.HasExited || attempt > 200)
                        return;
                    var candidate = new TcpClient();
                    try
                    {
                        await candidate.ConnectAsync(IPAddress.Loopback, remotePort, cancel.Token);
                        client = candidate;
                    }
                    catch (SocketException)
                    {
                        candidate.Dispose();
                        await Task.Delay(150, cancel.Token);
                    }
                }
            }
            else
            {
                var accept = listener.AcceptTcpClientAsync(cancel.Token).AsTask();
                var exit = console.WaitForExitAsync(cancel.Token);
                if (await Task.WhenAny(accept, exit) != accept)
                    return;
                client = await accept;
                listener.Stop();
            }
            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };

            if (await reader.ReadLineAsync(cancel.Token) is not { } first)
                return;
            using (var hello = JsonDocument.Parse(first))
            {
                if (hello.RootElement.GetProperty("token").GetString() != token)
                    return;
                processId = hello.RootElement.GetProperty("pid").GetInt32();
            }
            foreach (var (file, lines) in Breakpoints.All)
                SendBreakpoints(file, lines);
            Breakpoints.Changed += BreakpointsChanged;
            Send(new { cmd = "start" });

            while (await reader.ReadLineAsync(cancel.Token) is { } line)
            {
                using var message = JsonDocument.Parse(line);
                var root = message.RootElement;
                if (root.GetProperty("event").GetString() == "value")
                {
                    // The answer to a question about a value.
                    if (asked.Remove(root.GetProperty("id").GetInt32(), out var answer))
                        answer.TrySetResult(root.Clone());
                    continue;
                }
                if (root.GetProperty("event").GetString() != "stopped")
                    continue;
                var frames = root.GetProperty("stack").EnumerateArray().Select((frame, index) => new DebugFrame(
                    ToLocal(frame.GetProperty("file").GetString() ?? ""), frame.GetProperty("line").GetInt32(),
                    frame.GetProperty("name").GetString() ?? "",
                    [.. frame.GetProperty("locals").EnumerateArray().Select(VariableOf)], index)).ToList();
                IsStopped = true;
                Stopped?.Invoke(root.GetProperty("reason").GetString() ?? "",
                    root.TryGetProperty("error", out var error) ? error.GetString() : null, frames);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException or ObjectDisposedException)
        {
            // The program is gone, or what came was not the helper: either way the session is over.
            Trace.TraceInformation("Debug session ended: {0}", error.Message);
        }
        finally
        {
            End();
        }
    }

    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> asked = [];
    private int nextAsked;

    // [name, value, type, has members, expression]: the last is the name itself where it is left out.
    private static DebugVariable VariableOf(JsonElement item)
    {
        var name = item[0].GetString() ?? "";
        return new DebugVariable(name, item[1].GetString() ?? "", item[2].GetString() ?? "",
            Expression: item.GetArrayLength() > 4 ? item[4].GetString() : name,
            Expandable: item.GetArrayLength() > 3 && item[3].ValueKind == JsonValueKind.True);
    }

    // assign: an expression whose value the first one is given, before it is told.
    private async Task<JsonElement?> AskAsync(string expression, DebugFrame frame, bool children, string? assign = null)
    {
        if (!IsStopped || ended || writer is null)
            return null;
        var id = ++nextAsked;
        var answer = new TaskCompletionSource<JsonElement>();
        asked[id] = answer;
        Send(new { cmd = "eval", id, frame = frame.Id, expr = expression, children, assign });
        // No answer when the program goes on or ends meanwhile.
        return await Task.WhenAny(answer.Task, Task.Delay(10000)) == answer.Task ? await answer.Task : null;
    }

    public async Task<IReadOnlyList<DebugVariable>> ChildrenAsync(DebugVariable variable, DebugFrame frame)
    {
        if (variable.Expression is not { } expression || await AskAsync(expression, frame, children: true) is not { } reply ||
            !reply.TryGetProperty("items", out var items))
            return [];
        return [.. items.EnumerateArray().Select(VariableOf)];
    }

    public async Task<(DebugVariable? Changed, string? Error)> SetValueAsync(DebugVariable variable, DebugFrame frame, string value)
    {
        if (variable.Expression is not { } expression)
            return (null, "바꿀 수 없는 값입니다.");
        if (await AskAsync(expression, frame, children: false, value) is not { } reply)
            return (null, "프로그램이 멈춰 있지 않습니다.");
        if (reply.TryGetProperty("error", out var error))
            return (null, error.GetString());
        return (variable with
        {
            Value = reply.GetProperty("value").GetString() ?? "", Type = reply.GetProperty("type").GetString() ?? "",
            Expandable = reply.GetProperty("members").ValueKind == JsonValueKind.True
        }, null);
    }

    public async Task<DebugVariable> EvaluateAsync(string expression, DebugFrame frame)
    {
        if (await AskAsync(expression, frame, children: false) is not { } reply)
            return new DebugVariable(expression, "", "");
        if (reply.TryGetProperty("error", out var error))
            return new DebugVariable(expression, $"<{error.GetString()}>", "");
        return new DebugVariable(expression, reply.GetProperty("value").GetString() ?? "", reply.GetProperty("type").GetString() ?? "",
            Expression: expression, Expandable: reply.GetProperty("members").ValueKind == JsonValueKind.True);
    }

    private void BreakpointsChanged(string file) => SendBreakpoints(file, Breakpoints.Of(file));

    private void SendBreakpoints(string file, IEnumerable<Breakpoint> breakpoints) =>
        Send(new { cmd = "breaks", file = ToRemote(file), lines = breakpoints.Where(item => !item.Disabled).Select(item => new object?[] { item.Line, item.Condition }).ToArray() });

    private void Send(object message)
    {
        try
        {
            writer?.WriteLine(JsonSerializer.Serialize(message));
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The reading side notices the same and ends the session.
        }
    }

    // command: continue, step (into), next (over) or return (out).
    public void Resume(string command)
    {
        if (!IsStopped || ended)
            return;
        IsStopped = false;
        Send(new { cmd = command });
        Resumed?.Invoke();
    }

    // Stops the running program at the line it gets to next.
    public void Pause()
    {
        if (!IsStopped && !ended && writer is not null)
            Send(new { cmd = "pause" });
    }

    public void Stop()
    {
        if (ended)
            return;
        if (remote)
        {
            // The number of the process is one of the other system: its window is what is ended.
            try
            {
                if (host is { HasExited: false })
                    host.Kill(true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }
        }
        else if (processId != 0)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Kill();
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }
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
        listener.Stop();
        client?.Close();
        Ended?.Invoke();
    }

    public void Dispose() => Stop();

    private const string HelperScript = """
        import bdb, json, os, queue, socket, sys, threading, traceback


        def text_of(value):
            try:
                text = repr(value)
            except BaseException:
                return "<repr failed>"
            return text if len(text) <= 300 else text[:300] + "..."


        def has_members(value):
            try:
                if isinstance(value, (str, bytes, bytearray, int, float, complex, type(None))):
                    return False
                if isinstance(value, (list, tuple, dict, set, frozenset)):
                    return len(value) > 0
                return bool(getattr(value, "__dict__", None)) or bool(getattr(type(value), "__slots__", None))
            except BaseException:
                return False


        # What is shown below a value: [name, the value, the expression that is it].
        def members_of(value, expression):
            found = []
            if isinstance(value, dict):
                for key, item in list(value.items())[:300]:
                    found.append(["[%s]" % text_of(key), item, "(%s)[%r]" % (expression, key)])
            elif isinstance(value, (list, tuple)):
                for index, item in enumerate(value[:300]):
                    found.append(["[%d]" % index, item, "(%s)[%d]" % (expression, index)])
            elif isinstance(value, (set, frozenset)):
                for index, item in enumerate(list(value)[:300]):
                    found.append(["[%d]" % index, item, "list(%s)[%d]" % (expression, index)])
            else:
                names = list(getattr(value, "__dict__", None) or {})
                slots = getattr(type(value), "__slots__", None) or []
                names += [slots] if isinstance(slots, str) else list(slots)
                for name in names[:300]:
                    name = str(name)
                    if name.startswith("__") and name.endswith("__"):
                        continue
                    try:
                        found.append([name, getattr(value, name), "(%s).%s" % (expression, name)])
                    except BaseException:
                        pass
            return found


        def describe(frame, line):
            names = []
            try:
                items = sorted(frame.f_locals.items(), key=lambda item: str(item[0]))
            except BaseException:
                items = []
            for name, value in items[:300]:
                name = str(name)
                if name.startswith("__") and name.endswith("__"):
                    continue
                names.append([name, text_of(value), type(value).__name__, has_members(value)])
            file = frame.f_code.co_filename
            if not file.startswith("<"):
                file = os.path.abspath(file)
            return {"file": file, "line": line, "name": frame.f_code.co_name, "locals": names}


        class Debugger(bdb.Bdb):
            def __init__(self, reader, writer):
                super().__init__()
                self.reader = reader
                self.writer = writer
                self.commands = queue.Queue()
                self.started = False
                self.pausing = False
                self.thread = threading.main_thread().ident
                self.lock = threading.Lock()
                # The frames of the stop that was reported last, innermost first.
                self.frames = []

            # A question about a value while the program is stopped: an expression in a frame,
            # for its value or for what is below it.
            def evaluate(self, message):
                reply = {"event": "value", "id": message.get("id")}
                try:
                    frame = self.frames[int(message.get("frame") or 0)]
                    expression = message.get("expr") or ""
                    if message.get("assign") is not None:
                        given = eval(message.get("assign"), frame.f_globals, frame.f_locals)
                        if expression.isidentifier():
                            if expression in frame.f_locals or expression not in frame.f_globals:
                                frame.f_locals[expression] = given
                                try:
                                    # Before Python 3.13 the locals of a function are a copy that has to be written back.
                                    import ctypes
                                    ctypes.pythonapi.PyFrame_LocalsToFast(ctypes.py_object(frame), ctypes.c_int(0))
                                except BaseException:
                                    pass
                            else:
                                frame.f_globals[expression] = given
                        else:
                            scope = dict(frame.f_locals)
                            scope["__myide_given"] = given
                            exec(expression + " = __myide_given", frame.f_globals, scope)
                    value = eval(expression, frame.f_globals, frame.f_locals)
                    if message.get("children"):
                        reply["items"] = [[name, text_of(item), type(item).__name__, has_members(item), path]
                                          for name, item, path in members_of(value, expression)]
                    else:
                        reply.update(value=text_of(value), type=type(value).__name__, members=has_members(value))
                except BaseException as error:
                    reply["error"] = "%s: %s" % (type(error).__name__, error)
                self.send(reply)

            def send(self, message):
                data = (json.dumps(message) + "\n").encode("utf-8")
                with self.lock:
                    self.writer.write(data)
                    self.writer.flush()

            def read(self):
                try:
                    for raw in self.reader:
                        message = json.loads(raw.decode("utf-8"))
                        if message.get("cmd") == "breaks":
                            self.clear_all_file_breaks(message["file"])
                            for line, condition in message["lines"]:
                                self.set_break(message["file"], line, cond=condition or None)
                        elif message.get("cmd") == "pause":
                            self.pause()
                        else:
                            self.commands.put(message)
                except BaseException:
                    pass
                os._exit(1)

            # Asked for from the reading thread. The frames the program is in were entered untraced,
            # so each is told to report its lines from now on.
            def pause(self):
                self.pausing = True
                self._set_stopinfo(None, None)
                frame = sys._current_frames().get(self.thread)
                while frame is not None and frame is not self.botframe:
                    frame.f_trace = self.trace_dispatch
                    frame = frame.f_back

            def resume(self):
                self._set_stopinfo(self.botframe, None, -1)

            def user_line(self, frame):
                if not self.started:
                    self.started = True
                    if not self.break_here(frame):
                        self.resume()
                        return
                if frame.f_code.co_filename.startswith("<"):
                    self.set_step()
                    return
                # Frames entered while nothing was looked for are not traced yet, and stepping out
                # of this one has to stop in them.
                outer = frame
                while outer is not None and outer is not self.botframe:
                    outer.f_trace = self.trace_dispatch
                    outer = outer.f_back
                stack = []
                self.frames = []
                outer = frame
                while outer is not None and outer is not self.botframe:
                    stack.append(describe(outer, outer.f_lineno))
                    self.frames.append(outer)
                    outer = outer.f_back
                reason = "pause" if self.pausing else "break"
                self.pausing = False
                self.send({"event": "stopped", "reason": reason, "stack": stack})
                while True:
                    message = self.commands.get()
                    command = message.get("cmd")
                    if command == "eval":
                        self.evaluate(message)
                        continue
                    if command == "continue":
                        self.resume()
                    elif command == "step":
                        self.set_step()
                    elif command == "next":
                        self.set_next(frame)
                    elif command == "return":
                        if frame.f_back is None or frame.f_back is self.botframe:
                            self.resume()
                        else:
                            self.set_return(frame)
                    else:
                        continue
                    return


        def main():
            script = os.path.abspath(sys.argv[2])
            if sys.argv[1].startswith("listen:"):
                # Where the IDE cannot be reached, as from WSL, it comes here instead.
                server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                server.bind(("127.0.0.1", int(sys.argv[1][7:])))
                server.listen(1)
                connection, _ = server.accept()
                server.close()
            else:
                connection = socket.create_connection(("127.0.0.1", int(sys.argv[1])))
            debugger = Debugger(connection.makefile("rb"), connection.makefile("wb"))
            debugger.send({"event": "hello", "pid": os.getpid(), "token": os.environ.pop("MYIDE_DEBUG_TOKEN", "")})
            threading.Thread(target=debugger.read, daemon=True).start()
            while debugger.commands.get().get("cmd") != "start":
                pass

            sys.argv = [script] + sys.argv[3:]
            sys.path[0] = os.path.dirname(script)
            with open(script, "rb") as source:
                code = compile(source.read(), script, "exec")
            scope = {"__name__": "__main__", "__file__": script, "__builtins__": __builtins__,
                     "__doc__": None, "__package__": None, "__spec__": None}
            try:
                debugger.run(code, scope)
            except SystemExit:
                raise
            except BaseException:
                kind, value, trace = sys.exc_info()
                # What ran the script is left out: the trace starts at the script.
                own = trace
                while own is not None and os.path.normcase(os.path.abspath(own.tb_frame.f_code.co_filename)) != os.path.normcase(script):
                    own = own.tb_next
                trace = own or trace
                traceback.print_exception(kind, value, trace)
                sys.stderr.flush()
                stack = []
                debugger.frames = []
                while trace is not None:
                    stack.insert(0, describe(trace.tb_frame, trace.tb_lineno))
                    debugger.frames.insert(0, trace.tb_frame)
                    trace = trace.tb_next
                if stack:
                    error = "".join(traceback.format_exception_only(kind, value)).strip()
                    debugger.send({"event": "stopped", "reason": "exception", "error": error, "stack": stack})
                    # The program is over; this only keeps its last state to look at.
                    while True:
                        message = debugger.commands.get()
                        if message.get("cmd") != "eval":
                            break
                        debugger.evaluate(message)
                sys.exit(1)


        main()
        """;
}
