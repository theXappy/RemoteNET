using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Access;
using RemoteNET.Internal;
using RemoteNET.Processes;
using RemoteNET.Server.Messages;
using ScubaDiver.API;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace RemoteNET.Server
{
    // What rnet-server and its clients send each other: HTTP with JSON.
    // A server for another system needs /hello, /processes and /inspect to be a process lister.
    // /attach and /wait make its processes connectable: clients then talk to the divers directly. The rest is optional.
    /// <summary>
    /// Lets <see cref="RemoteMachine"/> on other computers list the processes of this one, and connect to them.
    /// A diver listens on this computer only, until a client asks for its process. From then on it also listens at
    /// the address that the client reached this server at, and the client talks to it directly.
    /// </summary>
    public sealed class MachineServer : IDisposable
    {
        private const int LongestRequest = 64 << 20;
        private readonly TcpListener _listener;
        private readonly string _key;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<int, LocalProcessMemory> _memory = new();
        private readonly ConcurrentDictionary<int, object> _attaching = new();
        private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();

        public IPEndPoint Address => (IPEndPoint)_listener.LocalEndpoint;
        /// <summary>One line for each thing that a client did</summary>
        public event Action<string> Log;

        public MachineServer(IPAddress address, int port, string key)
        {
            if (ServerKey.Normalize(key).Length < 8)
                throw new ArgumentException("The key must have at least 8 letters or digits");
            _key = key;
            _listener = new TcpListener(address, port);
            _listener.Start();
            _ = Accept();
        }

        private async Task Accept()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (SocketException) when (!_stop.IsCancellationRequested)
                {
                    continue; // That one client gave up
                }
                catch (Exception)
                {
                    return;
                }
                _clients[client] = 0;
                // Requests block, some of them for long
                _ = Task.Factory.StartNew(() => Serve(client), TaskCreationOptions.LongRunning);
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                string from = client.Client.RemoteEndPoint?.ToString();
                IPAddress reachedAt = ((IPEndPoint)client.Client.LocalEndPoint).Address;
                NetworkStream stream = Pipe.Prepare(client).GetStream();
                bool trusted = false;
                while (!_stop.IsCancellationRequested)
                {
                    using MemoryStream message = new();
                    // Strangers can't make us reserve much memory
                    SimpleHttpProtocolParser.ReadHttpMessageFromStream(stream, message, trusted ? LongestRequest : 16 << 10);
                    if (SimpleHttpEncoder.TryParseHttpRequest(message.ToArray(), out HttpRequestSummary request) == 0)
                        return;
                    if (!ServerKey.Matches(_key, request.QueryString.Get("key")))
                    {
                        Log?.Invoke($"{from} was refused: wrong key");
                        Thread.Sleep(500);
                        Respond(stream, HttpStatusCode.Unauthorized, new ServerErrorMessage { Error = "The key is wrong", Kind = nameof(ConnectProblem.WrongKey) });
                        return;
                    }
                    trusted = true;
                    try
                    {
                        switch (request.Url)
                        {
                            case "/download":
                                string path = Allowed(request);
                                using (FileStream file = Open(path))
                                {
                                    if (file.Length > int.MaxValue / 2)
                                        throw new IOException($"{path} is too large");
                                    byte[] bytes = new byte[file.Length];
                                    file.ReadExactly(bytes);
                                    Respond(stream, HttpStatusCode.OK, bytes, "application/octet-stream");
                                }
                                break;
                            default:
                                Respond(stream, HttpStatusCode.OK, Answer(request, from, reachedAt));
                                break;
                        }
                    }
                    catch (Exception ex) when (ex is not IOException { InnerException: SocketException })
                    {
                        string kind = ex switch
                        {
                            ConnectException connect => connect.Problem.ToString(),
                            AccessViolationException => "memory",
                            _ => null
                        };
                        Respond(stream, HttpStatusCode.InternalServerError, new ServerErrorMessage { Error = ex.Message, Kind = kind });
                    }
                }
            }
            catch (Exception)
            {
                // The client is gone
            }
            finally
            {
                _clients.TryRemove(client, out _);
                client.Dispose();
            }
        }

        private static void Respond(NetworkStream stream, HttpStatusCode status, object body) =>
            Respond(stream, status, JsonSerializer.SerializeToUtf8Bytes(body, ServerJson.Options), HttpResponseSummary.JsonMimeType);

        private static void Respond(NetworkStream stream, HttpStatusCode status, byte[] body, string type) =>
            SimpleHttpProtocolParser.WriteResponse(stream, new HttpResponseSummary { StatusCode = status, Body = body, ContentType = type, OtherHeaders = new Dictionary<string, string>() });

        private static int Id(HttpRequestSummary request) => int.Parse(request.QueryString.Get("pid") ?? throw new ArgumentException("Missing pid"));
        private static ulong At(HttpRequestSummary request) => ulong.Parse(request.QueryString.Get("address") ?? throw new ArgumentException("Missing address"));
        private static int Size(HttpRequestSummary request)
        {
            int size = int.Parse(request.QueryString.Get("size") ?? throw new ArgumentException("Missing size"));
            return size is >= 0 and <= LongestRequest ? size : throw new ArgumentException("Too much at once");
        }

        private static Process Get(int id)
        {
            try
            {
                return Process.GetProcessById(id);
            }
            catch (ArgumentException)
            {
                throw new ConnectException(ConnectProblem.Exited, "The process has ended");
            }
        }

        private object Answer(HttpRequestSummary request, string from, IPAddress reachedAt)
        {
            switch (request.Url)
            {
                case "/hello":
                    return new ServerHelloMessage { Protocol = ServerHelloMessage.CurrentProtocol, Machine = Environment.MachineName, System = "windows" };
                case "/processes":
                    return LocalProcessLister.Instance.List();
                case "/inspect":
                    return LocalProcessLister.Instance.Inspect((request.QueryString.Get("pids") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList());
                case "/attach":
                {
                    using Process process = Get(Id(request));
                    Log?.Invoke($"{from} connects to {process.ProcessName} ({process.Id})");
                    // Two clients at once must not inject twice
                    lock (_attaching.GetOrAdd(process.Id, _ => new object()))
                        return DiverSetup.Ensure(process, null, _stop.Token);
                }
                case "/wait":
                {
                    using Process process = Get(Id(request));
                    int port = (ushort)process.Id + (request.QueryString.Get("native") == "1" ? 2 : 0);
                    if (!RemoteAppFactory.WaitForDiver(process, "127.0.0.1", port, _stop.Token))
                        return false;
                    if (!reachedAt.Equals(IPAddress.Loopback))
                    {
                        using DiverCommunicator diver = new("127.0.0.1", port);
                        diver.Listen(reachedAt);
                    }
                    return true;
                }
                case "/modules":
                {
                    using Process process = Get(Id(request));
                    return TargetFiles.Modules(process);
                }
                case "/file":
                {
                    string path = Allowed(request);
                    return File.Exists(path) ? TargetFiles.Describe(path, request.QueryString.Get("hash") == "1") : new TargetFileMessage();
                }
                case "/memory/read":
                {
                    byte[] buffer = new byte[Size(request)];
                    int read = Memory(request).Read(At(request), buffer.AsSpan());
                    return Convert.ToBase64String(buffer, 0, read);
                }
                case "/memory/write":
                    Memory(request).Write(At(request), Convert.FromBase64String(request.BodyString));
                    return true;
                case "/memory/allocate":
                    return Memory(request).Allocate(Size(request));
                case "/memory/free":
                    Memory(request).Free(At(request));
                    return true;
                default:
                    throw new ArgumentException($"This server doesn't know {request.Url}. It may be older than its client");
            }
        }

        private LocalProcessMemory Memory(HttpRequestSummary request)
        {
            int id = Id(request);
            if (_memory.TryGetValue(id, out LocalProcessMemory memory))
            {
                if (!memory.HasExited)
                    return memory;
                // Another process may have the same number by now
                if (_memory.TryRemove(id, out memory))
                    memory.Dispose();
            }
            return _memory.GetOrAdd(id, _ => new LocalProcessMemory(id));
        }

        /// <summary>Only files that belong to a process: those it has loaded, and what is next to them</summary>
        private static string Allowed(HttpRequestSummary request)
        {
            string path = Path.GetFullPath(request.QueryString.Get("path") ?? throw new ArgumentException("Missing path"));
            using Process process = Get(Id(request));
            string folder = Path.GetDirectoryName(path);
            return TargetFiles.Modules(process).Any(m => IsIn(folder, Path.GetDirectoryName(m.Path)))
                ? path : throw new UnauthorizedAccessException($"{path} doesn't belong to {process.ProcessName}");
        }

        private static bool IsIn(string folder, string known) =>
            folder != null && known != null && (folder.Equals(known, StringComparison.OrdinalIgnoreCase) || folder.Equals(Path.Combine(known, "WPF"), StringComparison.OrdinalIgnoreCase));

        internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (TcpClient client in _clients.Keys)
                client.Dispose();
            foreach (LocalProcessMemory memory in _memory.Values)
                memory.Dispose();
        }
    }
}
