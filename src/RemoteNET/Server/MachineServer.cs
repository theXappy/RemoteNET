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
using ScubaDiver.API;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace RemoteNET.Server
{
    /// <summary>
    /// Lets <see cref="RemoteMachine"/> on other computers list the processes of this one, and connect to them.
    /// Divers keep listening on this computer only: their traffic goes through the server's own port.
    /// </summary>
    public sealed class MachineServer : IDisposable
    {
        private const int LongestRequest = 64 << 20;
        private readonly TcpListener _listener;
        private readonly string _key;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<int, RemoteMemory> _memory = new();
        private readonly ConcurrentDictionary<string, TcpClient> _callbacks = new();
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
            bool handedOver = false;
            try
            {
                string from = client.Client.RemoteEndPoint?.ToString();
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
                        Respond(stream, HttpStatusCode.Unauthorized, new ServerError { Error = "The key is wrong", Kind = nameof(ConnectProblem.WrongKey) });
                        return;
                    }
                    trusted = true;
                    try
                    {
                        switch (request.Url)
                        {
                            case "/tunnel":
                                Tunnel(client, stream, request);
                                handedOver = true;
                                return;
                            case "/callbacks":
                                Callbacks(client, stream, request);
                                return;
                            case "/callback":
                                handedOver = Callback(client, stream, request);
                                return;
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
                                Respond(stream, HttpStatusCode.OK, Answer(request, from));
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
                        Respond(stream, HttpStatusCode.InternalServerError, new ServerError { Error = ex.Message, Kind = kind });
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
                if (!handedOver)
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

        private object Answer(HttpRequestSummary request, string from)
        {
            switch (request.Url)
            {
                case "/hello":
                    return new ServerHello { Protocol = ServerHello.CurrentProtocol, Machine = Environment.MachineName, System = "windows" };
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
                    return RemoteAppFactory.WaitForDiver(process, "127.0.0.1", PortOf(request), _stop.Token);
                }
                case "/modules":
                {
                    using Process process = Get(Id(request));
                    return TargetFiles.Modules(process);
                }
                case "/file":
                {
                    string path = Allowed(request);
                    return File.Exists(path) ? TargetFiles.Describe(path, request.QueryString.Get("hash") == "1") : new TargetFile();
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

        private RemoteMemory Memory(HttpRequestSummary request)
        {
            int id = Id(request);
            if (_memory.TryGetValue(id, out RemoteMemory memory))
            {
                if (!memory.HasExited)
                    return memory;
                // Another process may have the same number by now
                if (_memory.TryRemove(id, out memory))
                    memory.Dispose();
            }
            return _memory.GetOrAdd(id, _ => new RemoteMemory(id));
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

        private static int PortOf(HttpRequestSummary request) => (ushort)Id(request) + (request.QueryString.Get("native") == "1" ? 2 : 0);

        /// <summary>From here on, the connection belongs to a diver</summary>
        private void Tunnel(TcpClient client, NetworkStream stream, HttpRequestSummary request)
        {
            using Process process = Get(Id(request));
            int port = PortOf(request);
            // Only divers, not any program that listens on this computer
            if (DiverDiscovery.QueryStatus(process, "127.0.0.1", port) != DiverState.Alive)
                throw new ConnectException(ConnectProblem.NoAnswer, "The diver doesn't answer");
            TcpClient diver = new();
            diver.Connect(IPAddress.Loopback, port);
            Respond(stream, HttpStatusCode.OK, true);
            _ = Pipe.Run(client, Pipe.Prepare(diver), _stop.Token);
        }

        /// <summary>
        /// Opens a port for divers to call the client back. This connection tells the client about each call, and it
        /// answers with a new connection to /callback. Lasts until the client closes it.
        /// </summary>
        private void Callbacks(TcpClient client, NetworkStream stream, HttpRequestSummary request)
        {
            TcpListener port = new(IPAddress.Loopback, 0);
            port.Start();
            try
            {
                Respond(stream, HttpStatusCode.OK, ((IPEndPoint)port.LocalEndpoint).Port);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            TcpClient diver = await port.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                            string id = Guid.NewGuid().ToString("N");
                            _callbacks[id] = Pipe.Prepare(diver);
                            Respond(stream, HttpStatusCode.OK, id);
                            _ = Task.Delay(15_000).ContinueWith(_ =>
                            {
                                // The client never came
                                if (_callbacks.TryRemove(id, out TcpClient left))
                                    left.Dispose();
                            });
                        }
                    }
                    catch (Exception)
                    {
                        // Closed below, or the client is gone, which the read below notices
                    }
                });
                // The client sends nothing more. This returns when it closes the connection
                stream.ReadByte();
            }
            finally
            {
                port.Stop();
            }
        }

        private bool Callback(TcpClient client, NetworkStream stream, HttpRequestSummary request)
        {
            if (!_callbacks.TryRemove(request.QueryString.Get("id") ?? "", out TcpClient diver))
                throw new ArgumentException("This call is no longer waiting");
            Respond(stream, HttpStatusCode.OK, true);
            _ = Pipe.Run(client, diver, _stop.Token);
            return true;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (TcpClient client in _clients.Keys.Concat(_callbacks.Values))
                client.Dispose();
            foreach (RemoteMemory memory in _memory.Values)
                memory.Dispose();
        }
    }
}
