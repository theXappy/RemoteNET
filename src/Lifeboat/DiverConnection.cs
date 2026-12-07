using System.Collections.Concurrent;
using System.Net.Sockets;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace Lifeboat
{
    public class DiverConnection
    {
        public TcpClient TcpClient { get; private set; }
        public bool Alive { get; private set; } = true;
        private readonly Task _writer;
        private readonly Task _reader;

        private BlockingCollection<HttpRequestSummary> _requests;
        private ConcurrentDictionary<string, HttpResponseSummary> _responses;
        private ConcurrentDictionary<string, AutoResetEvent> _responseReceivedEvents;

        public DiverConnection(TcpClient tcpClient)
        {
            TcpClient = tcpClient;
            _requests = new();
            _responses = new();
            _responseReceivedEvents = new ConcurrentDictionary<string, AutoResetEvent>();
            _writer = Task.Run(Writer);
            _reader = Task.Run(Reader);
        }

        private void Reader()
        {
            Console.WriteLine("[Diver Reader] Started");
            while (true)
            {
                HttpResponseSummary resp = null;
                try
                {
                    resp = SimpleHttpProtocolParser.ReadResponse(TcpClient.GetStream(), CancellationToken.None);
                }
                catch (IOException)
                {
                    break;
                }

                if (resp == null)
                    break;

                _responses[resp.RequestId] = resp;
                _responseReceivedEvents[resp.RequestId].Set();
            }
            Console.WriteLine("[Diver Reader] Exiting...");
            MarkDead();
        }

        /// <summary>
        /// Marks this diver connection as dead and fails every pending request, so clients get an
        /// error instead of waiting forever for a diver that is gone.
        /// </summary>
        private void MarkDead()
        {
            Alive = false;
            _requests.CompleteAdding();
            foreach (var kvp in _responseReceivedEvents)
            {
                _responses.TryAdd(kvp.Key, MakeDiverGoneResponse(kvp.Key));
                kvp.Value.Set();
            }
            try { TcpClient.Close(); } catch { }
        }

        public static HttpResponseSummary MakeDiverGoneResponse(string requestId)
        {
            var headers = new Dictionary<string, string> { ["requestId"] = requestId };
            return HttpResponseSummary.FromJson(System.Net.HttpStatusCode.ServiceUnavailable,
                "{\"error\":\"Lifeboat: the diver disconnected. It may reconnect shortly; retry the request.\"}", headers);
        }

        private void Writer()
        {
            Console.WriteLine("[Diver Writer] Started");
            try
            {
                foreach (HttpRequestSummary request in _requests.GetConsumingEnumerable())
                {
                    SimpleHttpProtocolParser.Write(TcpClient.GetStream(), request);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Diver Writer] Error: {ex.Message}");
                try { TcpClient.Close(); } catch { } // Makes the reader exit and mark us dead
            }
            Console.WriteLine("[Diver Writer] Exiting...");
        }

        public async Task<HttpResponseSummary> SendAsync(HttpRequestSummary req)
        {
            string oldId = req.RequestId;
            string newId = AllocateRequestId();
            req.RequestId = newId;

            AutoResetEvent responseEvent = new AutoResetEvent(false);
            _responseReceivedEvents[newId] = responseEvent;

            try
            {
                if (!Alive)
                    throw new InvalidOperationException();
                _requests.Add(req);
            }
            catch (InvalidOperationException)
            {
                // Diver is gone (adding completed)
                _responseReceivedEvents.TryRemove(newId, out _);
                return MakeDiverGoneResponse(oldId);
            }

            await responseEvent.WaitOneAsync();

            _responseReceivedEvents.TryRemove(newId, out _);
            if (!_responses.TryRemove(newId, out HttpResponseSummary resp))
                throw new Exception("Error: Reset event signaled but response was not found");

            resp.RequestId = oldId;
            return resp;
        }

        private int nextId = 10;
        public string AllocateRequestId()
        {
            int id = Interlocked.Increment(ref nextId);
            return id.ToString();
        }

    }
}
