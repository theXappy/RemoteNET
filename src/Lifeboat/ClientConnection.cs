using System.Net.Sockets;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace Lifeboat
{
    public class ClientConnection
    {
        public bool Alive { get; private set; }
        private TcpClient _client;
        private readonly Func<DiverConnection> _diverProvider;
        private HttpRequestSummary _firstRequest;

        private object _writeLock;
        private Task _worker;

        /// <param name="firstRequest">A request already read from the client's stream (may be null)</param>
        /// <param name="diverProvider">Returns the current diver connection (it may be replaced if the diver reconnects)</param>
        public ClientConnection(TcpClient client, HttpRequestSummary firstRequest, Func<DiverConnection> diverProvider)
        {
            Alive = true;
            _client = client;
            _firstRequest = firstRequest;
            _diverProvider = diverProvider;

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
                    HttpRequestSummary req = _firstRequest ?? SimpleHttpProtocolParser.ReadRequest(_client.GetStream(), CancellationToken.None);
                    _firstRequest = null;
                    if (req == null)
                    {
                        break;
                    }

                    DiverConnection diver = _diverProvider();
                    if (diver == null || !diver.Alive)
                    {
                        string id = req.RequestId;
                        HandleResponse(Task.FromResult(DiverConnection.MakeDiverGoneResponse(id)));
                        continue;
                    }
                    diver.SendAsync(req).ContinueWith(HandleResponse);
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
