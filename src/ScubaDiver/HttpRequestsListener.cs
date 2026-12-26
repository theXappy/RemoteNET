using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScubaDiver.API.Protocol.SimpleHttp;
using ScubaDiver.Hooking;

namespace ScubaDiver;

public static class RnetRequestsListenerFactory
{
    public static IRequestsListener Create(ushort port, bool reverse)
    {
        if (reverse)
        {
            return new RnetReverseRequestsListener(port);
        }

        return new RnetRequestsListener(port);
    }
}

public class RnetReverseRequestsListener : IRequestsListener
{
    private readonly ManualResetEvent _bootstrapStayAlive = new(true);
    private readonly object _writeLock = new();
    private int _port;
    private TcpClient _bootstrapClient;
    private Task _bootstrapTask = null;

    public event EventHandler<ScubaDiverMessage> RequestReceived;

    public RnetReverseRequestsListener(int reverseProxyPort)
    {
        _port = reverseProxyPort;
    }

    public void Start()
    {
        _bootstrapStayAlive.Set();
        _bootstrapClient = new TcpClient();
        var ipe = new IPEndPoint(IPAddress.Parse("127.0.0.1"), _port);
        _bootstrapClient.Connect(ipe);
        _bootstrapTask = Task.Factory.StartNew(BootstrapDispatcher, TaskCreationOptions.LongRunning);
    }

    // Lifeboat owns the port, and answers this request itself
    public void Listen(IPAddress address) => throw new NotSupportedException("Lifeboat should have done this");

    public void Stop()
    {
        _bootstrapClient.Close();
        _bootstrapStayAlive.Reset();
    }

    private void BootstrapDispatcher()
    {
        var client = _bootstrapClient;

        // Introduce ourselves to the proxy
        HttpRequestSummary intro =
            HttpRequestSummary.FromJson("/proxy_intro", new NameValueCollection(), "{\"role\":\"diver\"}");
        SimpleHttpProtocolParser.WriteRequest(client.GetStream(), intro);

        var introResp = SimpleHttpProtocolParser.ReadResponse(client.GetStream(), CancellationToken.None);
        if (introResp == null || !introResp.BodyString.Contains("\"status\":\"OK\""))
            throw new Exception("Diver couldn't register at Lifeboat");

        string listeningUrl = $"http://127.0.0.1:{_port}/";
        Logger.Debug($"[RnetReverseRequestsListener] Connected. Proxy should be available at: {listeningUrl}");

        Dispatcher(client);
    }

    private void Dispatcher(TcpClient client)
    {
        NetworkStream networkStream = client.GetStream();
        while (_bootstrapStayAlive.WaitOne(TimeSpan.FromMilliseconds(100)) && client.Connected)
        {
            HttpRequestSummary request = SimpleHttpProtocolParser.ReadRequest(networkStream, CancellationToken.None);
            if (request == null)
                continue;

            void RespondFunc(string body)
            {
                Dictionary<string, string> headers = new Dictionary<string, string>();
                string requestId = request.QueryString.Get("requestId");
                if (!string.IsNullOrWhiteSpace(requestId))
                    headers["requestId"] = requestId;

                var resp = HttpResponseSummary.FromJson(HttpStatusCode.OK, body, headers);
                // Requests are handled concurrently but share one socket. Serialize writes,
                // otherwise concurrent responses interleave and corrupt the stream.
                lock (_writeLock)
                    SimpleHttpProtocolParser.WriteResponse(networkStream, resp);
            }

            ScubaDiverMessage req =
                new ScubaDiverMessage(request.QueryString, request.Url, request.BodyString, RespondFunc);

            Task.Run(() => RequestReceived?.Invoke(this, req));
        }
    }

    public void WaitForExit()
    {
        try
        {
            _bootstrapTask.Wait();
        }
        catch (Exception e)
        {
            Logger.Debug($"[RnetReverseRequestsListener] WaitForExit() -- Dispatcher task exited with exception. Ex: " + e);
            return;
        }
    }

    public void Dispose()
    {
        _bootstrapStayAlive?.Dispose();
        RequestReceived = null;
    }

}


public class RnetRequestsListener : IRequestsListener
{
    private readonly ManualResetEvent _stayAlive = new(true);
    private readonly int _port;
    private TcpListener _listener;
    private readonly ConcurrentDictionary<IPAddress, TcpListener> _others = new();
    private Task _task = null;

    public event EventHandler<ScubaDiverMessage> RequestReceived;

    public RnetRequestsListener(int listenPort)
    {
        _port = listenPort;
        // Local only: whoever reaches this port can run code in the target
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        Console.WriteLine($"[RnetRequestsListener] Created listener at http://127.0.01:{listenPort}/help");
    }


    public void Start()
    {
        _stayAlive.Set();
        _listener.Start();
        _task = Task.Factory.StartNew(() => Dispatcher(_listener), TaskCreationOptions.LongRunning);
    }

    public void Listen(IPAddress address)
    {
        lock (_others)
        {
            if (_others.ContainsKey(address))
                return;
            TcpListener other = new TcpListener(address, _port);
            other.Start();
            _others[address] = other;
            Task.Factory.StartNew(() => Dispatcher(other), TaskCreationOptions.LongRunning);
        }
    }

    public void Stop()
    {
        _listener.Stop();
        foreach (TcpListener other in _others.Values)
            other.Stop();
        _stayAlive.Reset();
    }
    private void Dispatcher(TcpListener listener)
    {
        // Using a timeout we can make sure not to block if the
        // 'stayAlive' state changes to "reset" (which means we should die)
        while (_stayAlive.WaitOne(TimeSpan.FromMilliseconds(100)))
        {
            try
            {
                TcpClient client = listener.AcceptTcpClient();
                // Has its own thread, because it blocks as long as the client is connected
                Task.Factory.StartNew(() => HandleTcpClient(client), TaskCreationOptions.LongRunning);
            }
            catch (SocketException)
            {
                continue;
            }
        }
    }

    private void HandleTcpClient(TcpClient client)
    {
        // Requests from one client are handled concurrently but share one socket: serialize writes.
        object writeLock = new object();
        while (_stayAlive.WaitOne(TimeSpan.FromMilliseconds(100)) && client.Connected)
        {
            var request = SimpleHttpProtocolParser.ReadRequest(client.GetStream(), CancellationToken.None);
            if (request == null)
            {
                // Connection closed
                return;
            }

            void RespondFunc(string body)
            {
                Dictionary<string, string> headers = new Dictionary<string, string>();
                string requestId = request.QueryString.Get("requestId");
                if (!string.IsNullOrWhiteSpace(requestId))
                    headers["requestId"] = requestId;

                var resp = HttpResponseSummary.FromJson(HttpStatusCode.OK, body, headers);
                lock (writeLock)
                    SimpleHttpProtocolParser.WriteResponse(client.GetStream(), resp);
            }

            ScubaDiverMessage req =
                new ScubaDiverMessage(request.QueryString, request.Url, request.BodyString, RespondFunc);

            Task.Run(() => RequestReceived?.Invoke(this, req));
        }
    }

    public void WaitForExit()
    {
        try
        {
            _task.Wait();
        }
        catch
        {
        }
    }
    public void Dispose()
    {
        _stayAlive?.Dispose();
        RequestReceived = null;
    }
}

public class HttpRequestsListener : IRequestsListener
{
    private readonly ManualResetEvent _stayAlive = new(true);
    private HttpListener _listener;
    private Task _task = null;

    public event EventHandler<ScubaDiverMessage> RequestReceived;

    public HttpRequestsListener(int listenPort)
    {
        if (listenPort > ushort.MaxValue || listenPort < 0)
            throw new ArgumentException("Port out of range. Value: " + listenPort);

        HttpListener listener = new();
        string listeningUrl = $"http://127.0.0.1:{listenPort}/";
        listener.Prefixes.Add(listeningUrl);
        // Set timeout
        var manager = listener.TimeoutManager;
        manager.IdleConnection = TimeSpan.FromSeconds(5);
        listener.Start();
        Logger.Debug($"[HttpRequestsListener] Listening on {listeningUrl}...");

        _listener = listener;
    }

    public void Start()
    {
        _stayAlive.Set();
        _task = Task.Factory.StartNew(Dispatcher, TaskCreationOptions.LongRunning);
    }

    public void Listen(IPAddress address) => throw new NotSupportedException();

    public void Stop()
    {
        _stayAlive.Reset();
    }

    public void WaitForExit()
    {
        try
        {
            _task?.Wait();
        }
        catch
        {
        }
    }

    private void Dispatcher()
    {
        // Using a timeout we can make sure not to block if the
        // 'stayAlive' state changes to "reset" (which means we should die)
        while (_stayAlive.WaitOne(TimeSpan.FromMilliseconds(100)))
        {
            IAsyncResult asyncOperation = _listener.BeginGetContext(ListenerCallback, _listener);

            while (true)
            {
                if (asyncOperation.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(100)))
                {
                    // Async operation started! We can mov on to next request
                    break;
                }

                // Async event still awaiting new HTTP requests... It's a good time to check
                // if we were signaled to die
                if (!_stayAlive.WaitOne(TimeSpan.FromMilliseconds(100)))
                {
                    // Time to die.
                    // Leaving the inner loop will get us to the outter loop where _stayAlive is checked (again)
                    // and then it that loop will stop as well.
                    break;
                }
                // No singal of die command. We can continue waiting
            }
        }

        Logger.Debug("[DiverBase] HTTP Loop ended. Cleaning up");
    }

    private void ListenerCallback(IAsyncResult result)
    {
        try
        {
            HarmonyWrapper.Instance.RegisterFrameworkThread(Thread.CurrentThread.ManagedThreadId);

            HttpListener listener = (HttpListener)result.AsyncState;
            HttpListenerContext context;
            try
            {
                context = listener.EndGetContext(result);
            }
            catch (ObjectDisposedException)
            {
                Logger.Debug("[DiverBase][ListenerCallback] Listener was disposed. Exiting.");
                return;
            }
            catch (HttpListenerException e)
            {
                if (e.Message.StartsWith("The I/O operation has been aborted"))
                {
                    Logger.Debug($"[DiverBase][ListenerCallback] Listener was aborted. Exiting.");
                    return;
                }
                throw;
            }

            try
            {
                ScubaDiverMessage req = ParseRequest(context);
                RequestReceived(this, req);
            }
            catch (Exception e)
            {
                Console.WriteLine("[DiverBase] Task faulted! Exception:");
                Console.WriteLine(e);
            }
        }
        finally
        {
            HarmonyWrapper.Instance.UnregisterFrameworkThread(Thread.CurrentThread.ManagedThreadId);
        }
    }

    private static ScubaDiverMessage ParseRequest(HttpListenerContext requestContext)
    {
        var req = requestContext.Request;
        var response = requestContext.Response;
        string body;
        using (StreamReader sr = new(req.InputStream))
        {
            body = sr.ReadToEnd();
        }

        Action<string> responseSender = body =>
        {
            byte[] buffer = Encoding.UTF8.GetBytes(body);
            // Get a response stream and write the response to it.
            response.ContentLength64 = buffer.Length;
            response.ContentType = "application/json";
            Stream output = response.OutputStream;
            output.Write(buffer, 0, buffer.Length);
            // You must close the output stream.
            output.Close();
        };
        Dictionary<string, string> dict = req.QueryString.AllKeys.ToDictionary(key => key, key => req.QueryString.Get(key));

        return new ScubaDiverMessage(dict, req.Url.AbsolutePath, body, responseSender);
    }

    public void Dispose()
    {
        _stayAlive?.Dispose();
        RequestReceived = null;
    }
}