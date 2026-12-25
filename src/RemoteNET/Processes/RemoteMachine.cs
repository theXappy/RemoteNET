using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Access;
using RemoteNET.Server;
using ScubaDiver.API;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace RemoteNET.Processes
{
    /// <summary>
    /// Another computer that runs rnet-server: lists its processes, and connects to them. Can be used from any thread.
    /// Everything goes through the server's one port.
    /// </summary>
    public sealed class RemoteMachine : IProcessLister, IDisposable
    {
        public const int DefaultPort = 27100;
        private readonly string _key;
        private readonly ConcurrentBag<TcpClient> _idle = new();
        private bool _disposed;

        public string Host { get; }
        public int Port { get; }
        public ServerHello Hello { get; }
        public string MachineName => Hello.Machine;

        /// <exception cref="ConnectException">There is no server at this address, or it doesn't accept the key</exception>
        public RemoteMachine(string host, int port, string key)
        {
            (Host, Port, _key) = (host, port, key);
            Hello = Ask<ServerHello>("/hello");
            if (Hello?.Machine == null || Hello.Protocol != ServerHello.CurrentProtocol)
                throw new ConnectException(ConnectProblem.ServerUnreachable, $"The server at {host}:{port} is from another version of RemoteNET");
        }

        public IReadOnlyList<ProcessInfo> List() => Ask<List<ProcessInfo>>("/processes");

        public IReadOnlyList<ProcessDetails> Inspect(IReadOnlyCollection<int> ids) =>
            ids.Count == 0 ? Array.Empty<ProcessDetails>() : Ask<List<ProcessDetails>>("/inspect", new() { ["pids"] = string.Join(",", ids) });

        /// <summary>Puts a diver into a process over there, unless there is one</summary>
        internal AttachedProcess Attach(int id, CancellationToken cancellation = default) => Ask<AttachedProcess>("/attach", Of(id), cancellation: cancellation);

        internal bool WaitForDiver(int id, bool native, CancellationToken cancellation = default) => Ask<bool>("/wait", Of(id, native), cancellation: cancellation);

        internal DiverCommunicator Open(AttachedProcess target, bool native) =>
            new(Host, (ushort)target.Id + (native ? 2 : 0), new Route(this, target.Id, native), target.Token);

        internal IReadOnlyList<ProcessModuleInfo> Modules(int id) => Ask<List<ProcessModuleInfo>>("/modules", Of(id));

        /// <returns>Null when there is no such file</returns>
        internal TargetFile Describe(int id, string path, bool hash)
        {
            TargetFile file = Ask<TargetFile>("/file", new() { ["pid"] = id.ToString(), ["path"] = path, ["hash"] = hash ? "1" : "0" });
            return file.Path == null ? null : file;
        }

        internal byte[] Download(int id, string path) => Send("/download", new() { ["pid"] = id.ToString(), ["path"] = path }, null, default);

        internal int ReadMemory(int id, ulong address, Span<byte> buffer)
        {
            int done = 0;
            while (done < buffer.Length)
            {
                int size = Math.Min(buffer.Length - done, 16 << 20);
                byte[] part = Convert.FromBase64String(Ask<string>("/memory/read", At(id, address + (ulong)done, size)));
                part.CopyTo(buffer.Slice(done));
                done += part.Length;
                if (part.Length < size)
                    break;
            }
            return done;
        }

        internal void WriteMemory(int id, ulong address, ReadOnlySpan<byte> bytes) => Ask<bool>("/memory/write", At(id, address), Convert.ToBase64String(bytes));
        internal ulong Allocate(int id, int size) => Ask<ulong>("/memory/allocate", At(id, 0, size));
        internal void Free(int id, ulong address) => Ask<bool>("/memory/free", At(id, address));

        private static Dictionary<string, string> Of(int id, bool native = false) => new() { ["pid"] = id.ToString(), ["native"] = native ? "1" : "0" };
        private static Dictionary<string, string> At(int id, ulong address, int size = 0) => new()
            { ["pid"] = id.ToString(), ["address"] = address.ToString(CultureInfo.InvariantCulture), ["size"] = size.ToString(CultureInfo.InvariantCulture) };

        private T Ask<T>(string path, Dictionary<string, string> query = null, string body = null, CancellationToken cancellation = default) =>
            JsonSerializer.Deserialize<T>(Send(path, query, body, cancellation), ServerJson.Options);

        private byte[] Send(string path, Dictionary<string, string> query, string body, CancellationToken cancellation)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            while (_idle.TryTake(out TcpClient known))
            {
                // Closed by the server in the meantime?
                if (known.Client.Poll(0, SelectMode.SelectRead))
                {
                    known.Dispose();
                    continue;
                }
                return Send(known, path, query, body, cancellation);
            }
            return Send(Dial(), path, query, body, cancellation);
        }

        private byte[] Send(TcpClient client, string path, Dictionary<string, string> query, string body, CancellationToken cancellation)
        {
            bool fine = false;
            try
            {
                using CancellationTokenRegistration _ = cancellation.Register(client.Dispose);
                byte[] answer = Exchange(client, path, query, body);
                fine = true;
                return answer;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new ConnectException(ConnectProblem.ServerUnreachable, $"The connection to {Host}:{Port} was lost", ex);
            }
            finally
            {
                if (fine && !_disposed)
                    _idle.Add(client);
                else
                    client.Dispose();
            }
        }

        private TcpClient Dial()
        {
            TcpClient client = new();
            try
            {
                if (!client.ConnectAsync(Host, Port).Wait(TimeSpan.FromSeconds(6)))
                    throw new TimeoutException("it didn't answer in time");
                return Pipe.Prepare(client);
            }
            catch (Exception ex)
            {
                client.Dispose();
                string reason = (ex as AggregateException)?.InnerException?.Message ?? ex.Message;
                throw new ConnectException(ConnectProblem.ServerUnreachable, $"There is no answer from {Host}:{Port}: {reason}. Is rnet-server running there?", ex);
            }
        }

        /// <summary>One request and its answer</summary>
        private byte[] Exchange(TcpClient client, string path, Dictionary<string, string> query, string body)
        {
            NetworkStream stream = client.GetStream();
            query ??= new();
            query["key"] = _key;
            SimpleHttpProtocolParser.WriteRequest(stream, HttpRequestSummary.FromJson(path, query, body));
            HttpResponseSummary response = SimpleHttpProtocolParser.ReadResponse(stream, default);
            if (response.StatusCode == HttpStatusCode.OK)
                return response.Body;

            ServerError error = null;
            try
            {
                error = JsonSerializer.Deserialize<ServerError>(response.Body, ServerJson.Options);
            }
            catch (JsonException)
            {
            }
            string message = error?.Error ?? $"{Host}:{Port} isn't an rnet-server";
            if (error?.Kind == "memory")
                throw new AccessViolationException(message);
            if (error == null || Enum.TryParse(error.Kind, out ConnectProblem _))
                throw new ConnectException(error == null ? ConnectProblem.ServerUnreachable : Enum.Parse<ConnectProblem>(error.Kind), message);
            throw new RemoteMachineException(message);
        }

        public void Dispose()
        {
            _disposed = true;
            while (_idle.TryTake(out TcpClient client))
                client.Dispose();
        }

        /// <summary>To one side of one diver, and back</summary>
        private sealed class Route : IDiverRoute
        {
            private readonly RemoteMachine _machine;
            private readonly int _id;
            private readonly bool _native;
            private TcpClient _calls;

            public Route(RemoteMachine machine, int id, bool native) => (_machine, _id, _native) = (machine, id, native);

            public TcpClient Connect() => Open("/tunnel", Of(_id, _native), out _);

            private TcpClient Open(string path, Dictionary<string, string> query, out byte[] answer)
            {
                TcpClient client = _machine.Dial();
                try
                {
                    answer = _machine.Exchange(client, path, query, null);
                    return client;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }

            public int OpenCallbacks(int localPort)
            {
                TcpClient calls = _calls = Open("/callbacks", new(), out byte[] port);
                new Thread(() => Listen(calls, localPort)) { IsBackground = true, Name = "Calls from " + _machine.MachineName }.Start();
                return JsonSerializer.Deserialize<int>(port, ServerJson.Options);
            }

            private void Listen(TcpClient calls, int localPort)
            {
                try
                {
                    while (true)
                    {
                        HttpResponseSummary call = SimpleHttpProtocolParser.ReadResponse(calls.GetStream(), default);
                        string id = JsonSerializer.Deserialize<string>(call.Body, ServerJson.Options);
                        _ = Task.Run(() => Answer(id, localPort));
                    }
                }
                catch (Exception)
                {
                    // Closed, by us or by the server
                }
            }

            private async Task Answer(string id, int localPort)
            {
                TcpClient far = null, near = new();
                try
                {
                    far = Open("/callback", new() { ["id"] = id }, out _);
                    near.Connect(IPAddress.Loopback, localPort);
                    // The diver asks for the port on its side, and Windows only gives us requests for the port on ours
                    byte[] head = ReadHead(far.GetStream(), localPort);
                    near.GetStream().Write(head);
                }
                catch (Exception)
                {
                    far?.Dispose();
                    near.Dispose();
                    return;
                }
                await Pipe.Run(far, Pipe.Prepare(near)).ConfigureAwait(false);
            }

            private static byte[] ReadHead(NetworkStream stream, int localPort)
            {
                StringBuilder head = new();
                while (!(head.Length >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n'))
                {
                    int letter = stream.ReadByte();
                    if (letter < 0 || head.Length > 64 << 10)
                        throw new IOException("The call ended early");
                    head.Append((char)letter);
                }
                IEnumerable<string> lines = head.ToString().Split("\r\n").Select(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase) ? $"Host: 127.0.0.1:{localPort}" : l);
                return Encoding.Latin1.GetBytes(string.Join("\r\n", lines));
            }

            public void CloseCallbacks()
            {
                _calls?.Dispose();
                _calls = null;
            }
        }
    }

    /// <summary>Something went wrong on the other computer</summary>
    public class RemoteMachineException : Exception
    {
        public RemoteMachineException(string message) : base(message) { }
    }
}
