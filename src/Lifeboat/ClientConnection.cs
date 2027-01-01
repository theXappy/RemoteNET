using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace Lifeboat
{
    public class ClientConnection
    {
        public bool Alive { get; private set; }
        private TcpClient _client;
        private DiverConnection _diver;
        private readonly Action<IPAddress> _listen;

        private object _writeLock;
        private Task _worker;

        public ClientConnection(TcpClient client, DiverConnection diver, Action<IPAddress> listen)
        {
            Alive = true;
            _client = client;
            _diver = diver;
            _listen = listen;

            _writeLock = new object();
            _worker = Task.Run(Work);
        }

        private void Work()
        {
            Console.WriteLine("[Client Worker] Started");
            while (true)
            {
                try
                {
                    HttpRequestSummary req = SimpleHttpProtocolParser.ReadRequest(_client.GetStream(), CancellationToken.None);
                    if (req == null)
                    {
                        break;
                    }

                    if (req.Url == "/listen")
                    {
                        // The port is ours, not the diver's
                        HandleResponse(Task.Run(() => Listen(req)));
                        continue;
                    }

                    _diver.SendAsync(req).ContinueWith(HandleResponse);
                }
                catch (IOException)
                {
                    // Probably just a client disconnect
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Client Worker] Error in worker loop. Ex: {ex}");
                    break;
                }
            }

            Console.WriteLine($"[Client Worker] Closing client");
            try
            {
                _client.Close();
            }
            catch (Exception)
            {
                // ignored
            }

            Alive = false;
            Console.WriteLine("[Client Worker] Finished");
        }

        private HttpResponseSummary Listen(HttpRequestSummary req)
        {
            string body = "{\"status\":\"OK\"}";
            try
            {
                _listen(IPAddress.Parse(req.QueryString.Get("address")));
            }
            catch (Exception ex)
            {
                body = JsonSerializer.Serialize(new { error = ex.Message, stackTrace = "" });
            }
            return HttpResponseSummary.FromJson(HttpStatusCode.OK, body, new Dictionary<string, string> { ["requestId"] = req.RequestId });
        }

        private void HandleResponse(Task<HttpResponseSummary> task)
        {
            lock (_writeLock)
            {
                try
                {
                    SimpleHttpProtocolParser.WriteResponse(_client.GetStream(), task.Result);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ClientConnection] Error while writing a response to a client. Ex: {ex}");
                }
            }
        }
    }
}
