using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MyIDE;

internal sealed record DebugVariable(string Name, string Value, string Type)
{
    public string TypeNote => $"    ({Type})";
}

internal sealed record DebugFrame(string File, int Line, string Name, IReadOnlyList<DebugVariable> Variables)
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

    public PythonDebugger()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MyIDE");
        Directory.CreateDirectory(directory);
        helper = Path.Combine(directory, "myide_debug.py");
        File.WriteAllText(helper, HelperScript, new UTF8Encoding(false));
        listener.Start(1);
    }

    // What goes between the interpreter and the script on the command line.
    public string CommandPrefix => $"\"{helper}\" {((IPEndPoint)listener.LocalEndpoint).Port} ";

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
        try
        {
            var accept = listener.AcceptTcpClientAsync(cancel.Token).AsTask();
            var exit = console.WaitForExitAsync(cancel.Token);
            if (await Task.WhenAny(accept, exit) != accept)
                return;
            client = await accept;
            listener.Stop();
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
                if (root.GetProperty("event").GetString() != "stopped")
                    continue;
                var frames = root.GetProperty("stack").EnumerateArray().Select(frame => new DebugFrame(
                    frame.GetProperty("file").GetString() ?? "", frame.GetProperty("line").GetInt32(),
                    frame.GetProperty("name").GetString() ?? "",
                    [.. frame.GetProperty("locals").EnumerateArray().Select(item =>
                        new DebugVariable(item[0].GetString() ?? "", item[1].GetString() ?? "", item[2].GetString() ?? ""))])).ToList();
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

    private void BreakpointsChanged(string file) => SendBreakpoints(file, Breakpoints.Of(file));

    private void SendBreakpoints(string file, IEnumerable<Breakpoint> breakpoints) =>
        Send(new { cmd = "breaks", file, lines = breakpoints.Select(item => new object?[] { item.Line, item.Condition }).ToArray() });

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
        if (processId != 0)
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
                names.append([name, text_of(value), type(value).__name__])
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
                outer = frame
                while outer is not None and outer is not self.botframe:
                    stack.append(describe(outer, outer.f_lineno))
                    outer = outer.f_back
                reason = "pause" if self.pausing else "break"
                self.pausing = False
                self.send({"event": "stopped", "reason": reason, "stack": stack})
                while True:
                    command = self.commands.get().get("cmd")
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
            port = int(sys.argv[1])
            script = os.path.abspath(sys.argv[2])
            connection = socket.create_connection(("127.0.0.1", port))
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
                while trace is not None:
                    stack.insert(0, describe(trace.tb_frame, trace.tb_lineno))
                    trace = trace.tb_next
                if stack:
                    error = "".join(traceback.format_exception_only(kind, value)).strip()
                    debugger.send({"event": "stopped", "reason": "exception", "error": error, "stack": stack})
                    # The program is over; this only keeps its last state to look at.
                    debugger.commands.get()
                sys.exit(1)


        main()
        """;
}
