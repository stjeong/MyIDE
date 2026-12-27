using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;

namespace FxDebug
{
    // FxDebug --server=PORT: waits for MyIDE on the port and speaks the Debug Adapter Protocol with
    // it, the part of it MyIDE uses, about one .NET Framework program run under the Engine.
    // With --mono the program is one on the Mono runtime, as on an Android device, that waits for a
    // debugger on the port the launch request names as its program. With --native it is a native
    // program, as a C++ project makes, run under the debugger engine of Windows.
    internal static class Program
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private static readonly object Writing = new object();
        private static IDebugEngine Engine;
        private static Stream stream;
        private static int sequence;
        private static Dictionary<string, object> launch;

        [MTAThread]
        private static int Main(string[] args)
        {
            // FxDebug --xslt XML XSLT OUTPUT [--scripts]: not a debugger at all, but the .NET Framework
            // doing an XSLT transform for MyIDE, as it alone runs the scripts (msxsl:script) of a
            // style sheet. What went wrong is written to the error stream, and the exit code is 1.
            if (args.Length >= 4 && args[0] == "--xslt")
            {
                try
                {
                    var transform = new System.Xml.Xsl.XslCompiledTransform();
                    transform.Load(args[2], new System.Xml.Xsl.XsltSettings(true, args.Contains("--scripts")), new System.Xml.XmlUrlResolver());
                    using (var buffer = new MemoryStream())
                    {
                        using (var reader = System.Xml.XmlReader.Create(args[1], new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore }))
                            transform.Transform(reader, new System.Xml.Xsl.XsltArgumentList(), buffer);
                        File.WriteAllBytes(args[3], buffer.ToArray());
                    }
                    return 0;
                }
                catch (Exception error)
                {
                    var style = error as System.Xml.Xsl.XsltException;
                    var where = style != null && style.LineNumber > 0 ? " (" + Path.GetFileName(style.SourceUri ?? args[2]) + " " + style.LineNumber + "행)" : "";
                    var bytes = Encoding.UTF8.GetBytes(where + ": " + (error.InnerException ?? error).Message);
                    using (var errors = Console.OpenStandardError())
                        errors.Write(bytes, 0, bytes.Length);
                    return 1;
                }
            }
            // FxDebug --hold-console PROCESS PROGRAM: keeps the console of a program that was debugged open.
            if (args.Length >= 2 && args[0] == "--hold-console")
                return ConsoleHold.Run(args);
            var port = 4711;
            foreach (var argument in args)
            {
                if (argument.StartsWith("--server=", StringComparison.Ordinal))
                    port = int.Parse(argument.Substring(9));
            }
            Engine = args.Contains("--mono") ? new MonoEngine() : args.Contains("--native") ? (IDebugEngine)new NativeEngine() : new Engine();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            using (var client = listener.AcceptTcpClient())
            {
                listener.Stop();
                stream = client.GetStream();
                Engine.Stopped += (reason, thread, text) =>
                {
                    var body = new Dictionary<string, object> { ["reason"] = reason, ["threadId"] = (int)thread, ["allThreadsStopped"] = true };
                    if (text != null)
                        body["text"] = text;
                    Event("stopped", body);
                };
                Engine.Output += text => Event("output", new Dictionary<string, object> { ["category"] = "stdout", ["output"] = text });
                Engine.Exited += () => Event("terminated", new Dictionary<string, object>());
                try
                {
                    while (Read() is Dictionary<string, object> message)
                    {
                        if (!Handle(message))
                            break;
                    }
                }
                catch (Exception error) when (error is IOException || error is SocketException || error is ObjectDisposedException)
                {
                    // MyIDE is gone.
                }
                Engine.Terminate();
            }
            return 0;
        }

        private static Dictionary<string, object> Read()
        {
            var header = new List<byte>();
            while (header.Count < 4 || header[header.Count - 4] != 13 || header[header.Count - 3] != 10 ||
                   header[header.Count - 2] != 13 || header[header.Count - 1] != 10)
            {
                var one = stream.ReadByte();
                if (one < 0)
                    return null;
                header.Add((byte)one);
            }
            var length = 0;
            foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split('\n'))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line.Substring(15).Trim());
            }
            var body = new byte[length];
            for (var read = 0; read < length;)
            {
                var count = stream.Read(body, read, length - read);
                if (count <= 0)
                    return null;
                read += count;
            }
            return Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body));
        }

        private static void Send(Dictionary<string, object> message)
        {
            lock (Writing)
            {
                message["seq"] = ++sequence;
                var body = Encoding.UTF8.GetBytes(Json.Serialize(message));
                var head = Encoding.ASCII.GetBytes("Content-Length: " + body.Length + "\r\n\r\n");
                try
                {
                    stream.Write(head.Concat(body).ToArray(), 0, head.Length + body.Length);
                    stream.Flush();
                }
                catch (Exception error) when (error is IOException || error is ObjectDisposedException)
                {
                }
            }
        }

        private static void Event(string name, Dictionary<string, object> body) =>
            Send(new Dictionary<string, object> { ["type"] = "event", ["event"] = name, ["body"] = body });

        private static void Respond(Dictionary<string, object> request, object body, string failure = null)
        {
            var response = new Dictionary<string, object>
            {
                ["type"] = "response", ["request_seq"] = request["seq"], ["command"] = request["command"], ["success"] = failure == null
            };
            if (failure != null)
            {
                response["message"] = failure;
                response["body"] = new Dictionary<string, object> { ["error"] = new Dictionary<string, object> { ["id"] = 1, ["format"] = failure } };
            }
            else if (body != null)
            {
                response["body"] = body;
            }
            Send(response);
        }

        private static Dictionary<string, object> Arguments(Dictionary<string, object> request) =>
            request.TryGetValue("arguments", out var value) && value is Dictionary<string, object> arguments
                ? arguments : new Dictionary<string, object>();

        private static int Number(Dictionary<string, object> values, string name) =>
            values.TryGetValue(name, out var value) && value != null ? Convert.ToInt32(value) : 0;

        private static string Text(Dictionary<string, object> values, string name) =>
            values.TryGetValue(name, out var value) ? value as string ?? "" : "";

        // false ends the session.
        private static bool Handle(Dictionary<string, object> request)
        {
            var arguments = Arguments(request);
            switch (request["command"] as string)
            {
                case "initialize":
                    Respond(request, new Dictionary<string, object> { ["supportsConfigurationDoneRequest"] = true });
                    Event("initialized", new Dictionary<string, object>());
                    break;
                case "launch":
                    launch = arguments;
                    Respond(request, null);
                    break;
                case "setBreakpoints":
                {
                    var path = arguments["source"] is Dictionary<string, object> source ? Text(source, "path") : "";
                    var lines = (arguments.TryGetValue("breakpoints", out var list) && list is IEnumerable items
                            ? items.OfType<Dictionary<string, object>>().Select(item => Number(item, "line")) : Enumerable.Empty<int>())
                        .ToArray();
                    try
                    {
                        Engine.SetBreakpoints(path, lines);
                    }
                    catch (System.Runtime.InteropServices.COMException error)
                    {
                        Respond(request, null, error.Message);
                        break;
                    }
                    Respond(request, new Dictionary<string, object>
                    {
                        ["breakpoints"] = lines.Select(line => new Dictionary<string, object> { ["verified"] = true, ["line"] = line }).ToArray()
                    });
                    break;
                }
                case "configurationDone":
                    try
                    {
                        var environment = new Dictionary<string, string>();
                        if (launch != null && launch.TryGetValue("env", out var given) && given is Dictionary<string, object> pairs)
                        {
                            foreach (var pair in pairs)
                                environment[pair.Key] = Convert.ToString(pair.Value);
                        }
                        var parameters = launch != null && launch.TryGetValue("args", out var values) && values is IEnumerable strings
                            ? strings.OfType<string>().ToArray() : new string[0];
                        Engine.Launch(Text(launch ?? arguments, "program"), parameters, Text(launch ?? arguments, "cwd"), environment);
                        Respond(request, null);
                    }
                    catch (Exception error)
                    {
                        Respond(request, null, "프로그램을 디버거에서 시작하지 못했습니다: " + error.Message);
                    }
                    break;
                case "threads":
                    Respond(request, new Dictionary<string, object>
                    {
                        ["threads"] = Engine.Threads.Select(id => new Dictionary<string, object> { ["id"] = (int)id, ["name"] = "Thread " + id }).ToArray()
                    });
                    break;
                case "stackTrace":
                {
                    var frames = Engine.StackOf((uint)Number(arguments, "threadId"));
                    Respond(request, new Dictionary<string, object>
                    {
                        ["stackFrames"] = frames.Select(frame => new Dictionary<string, object>
                        {
                            ["id"] = frame.Id, ["name"] = frame.Name, ["line"] = frame.Line, ["column"] = 1,
                            ["source"] = new Dictionary<string, object> { ["name"] = Path.GetFileName(frame.File), ["path"] = frame.File }
                        }).ToArray(),
                        ["totalFrames"] = frames.Count
                    });
                    break;
                }
                case "scopes":
                    Respond(request, new Dictionary<string, object>
                    {
                        ["scopes"] = new[]
                        {
                            new Dictionary<string, object>
                            {
                                ["name"] = "Locals", ["variablesReference"] = Number(arguments, "frameId"), ["expensive"] = false
                            }
                        }
                    });
                    break;
                case "variables":
                    Respond(request, new Dictionary<string, object>
                    {
                        // A number from the first reference on is a value that has members, below it a frame.
                        ["variables"] = (Number(arguments, "variablesReference") is var asked && asked >= Watched.FirstReference
                                ? Engine.ChildrenOf(asked) : Engine.VariablesOf(asked)).Select(variable =>
                            new Dictionary<string, object>
                            {
                                ["name"] = variable.Name, ["value"] = variable.Value, ["type"] = variable.Type,
                                ["variablesReference"] = variable.Reference
                            }).ToArray()
                    });
                    break;
                case "setVariable":
                {
                    var changed = Engine.SetValue(Number(arguments, "variablesReference"), Text(arguments, "name"), Text(arguments, "value"));
                    if (changed.Value != null && changed.Value.StartsWith("<", StringComparison.Ordinal) &&
                        changed.Value.EndsWith(">", StringComparison.Ordinal))
                        Respond(request, null, changed.Value.Substring(1, changed.Value.Length - 2));
                    else
                        Respond(request, new Dictionary<string, object>
                        {
                            ["value"] = changed.Value, ["type"] = changed.Type, ["variablesReference"] = changed.Reference
                        });
                    break;
                }
                case "evaluate":
                {
                    var seen = Engine.Evaluate(Number(arguments, "frameId"), Text(arguments, "expression"));
                    Respond(request, new Dictionary<string, object>
                    {
                        ["result"] = seen.Value, ["type"] = seen.Type, ["variablesReference"] = seen.Reference
                    });
                    break;
                }
                case "continue":
                    Respond(request, new Dictionary<string, object> { ["allThreadsContinued"] = true });
                    Engine.Continue();
                    break;
                case "next":
                case "stepIn":
                case "stepOut":
                    Respond(request, null);
                    Engine.Step((string)request["command"]);
                    break;
                case "pause":
                    Respond(request, null);
                    Engine.Pause();
                    break;
                case "disconnect":
                    Engine.Terminate();
                    Respond(request, null);
                    return false;
                default:
                    Respond(request, null, "지원하지 않는 요청입니다: " + request["command"]);
                    break;
            }
            return true;
        }
    }
}
