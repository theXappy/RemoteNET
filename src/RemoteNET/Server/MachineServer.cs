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
    /// Divers keep listening on this computer only: their traffic goes through the server's own port.
    /// </summary>
    public sealed class MachineServer : IDisposable
    {
        private const int LongestRequest = 64 << 20;
        private readonly TcpListener _listener;
        private readonly string _key;
        private readonly CancellationTokenSource _stop = new();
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
                        Respond(stream, HttpStatusCode.OK, Answer(request, from));
                    }
                    catch (Exception ex) when (ex is not IOException { InnerException: SocketException })
                    {
                        string kind = ex switch
                        {
                            ConnectException connect => connect.Problem.ToString(),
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

        private object Answer(HttpRequestSummary request, string from)
        {
            switch (request.Url)
            {
                case "/hello":
                    return new ServerHelloMessage { Protocol = ServerHelloMessage.CurrentProtocol, Machine = Environment.MachineName, System = "windows" };
                case "/processes":
                    return LocalProcessLister.Instance.List();
                case "/inspect":
                    return LocalProcessLister.Instance.Inspect((request.QueryString.Get("pids") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList());
                default:
                    throw new ArgumentException($"This server doesn't know {request.Url}. It may be older than its client");
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (TcpClient client in _clients.Keys)
                client.Dispose();
        }
    }
}
