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
using RemoteNET.Server.Messages;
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
        public ServerHelloMessage Hello { get; }
        public string MachineName => Hello.Machine;

        /// <exception cref="ConnectException">There is no server at this address, or it doesn't accept the key</exception>
        public RemoteMachine(string host, int port, string key)
        {
            (Host, Port, _key) = (host, port, key);
            Hello = Ask<ServerHelloMessage>("/hello");
            if (Hello?.Machine == null || Hello.Protocol != ServerHelloMessage.CurrentProtocol)
                throw new ConnectException(ConnectProblem.ServerUnreachable, $"The server at {host}:{port} is from another version of RemoteNET");
        }

        public IReadOnlyList<ProcessInfo> List() => Ask<List<ProcessInfo>>("/processes");

        public IReadOnlyList<ProcessDetails> Inspect(IReadOnlyCollection<int> ids) =>
            ids.Count == 0 ? Array.Empty<ProcessDetails>() : Ask<List<ProcessDetails>>("/inspect", new() { ["pids"] = string.Join(",", ids) });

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

            ServerErrorMessage error = null;
            try
            {
                error = JsonSerializer.Deserialize<ServerErrorMessage>(response.Body, ServerJson.Options);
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
    }

    /// <summary>Something went wrong on the other computer</summary>
    public class RemoteMachineException : Exception
    {
        public RemoteMachineException(string message) : base(message) { }
    }
}
