using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ScubaDiver.API.Protocol.SimpleHttp;

namespace Lifeboat;

public class Program
{
    static bool HandleCommandLineArgs(string[] args, out int pid, out int diverPort)
    {
        pid = 0;
        diverPort = 0;
        string helpText = "Usage: lifeboat.exe <pid with diver> <port offset (optional)>";

        // Check for -h flag
        if (args.Contains("-h"))
        {
            Console.WriteLine(helpText);
            return false;
        }

        // Check if there are enough arguments
        if (args.Length < 1)
        {
            Console.WriteLine("Error: not enough arguments provided.");
            Console.WriteLine(helpText);
            return false;
        }

        // Attempt to parse arguments
        if (!int.TryParse(args[0], out pid))
        {
            Console.WriteLine("Error: invalid argument 'pid'.");
            Console.WriteLine(helpText);
            return false;
        }
        diverPort = pid;

        // Attempt to offset (optional)
        // Offset is optional anyway...
        if (args.Length > 1)
        {
            if (!int.TryParse(args[1], out int offset))
            {
                Console.WriteLine("Error: invalid argument 'offset'.");
                Console.WriteLine(helpText);
                return false;

            }
            diverPort += offset;
        }

        return true;
    }

    static void SendRejectRole(TcpClient client, string requestId, string error)
    {
        Dictionary<string, string> dict = new Dictionary<string, string>();
        dict["requestId"] = requestId;
        HttpResponseSummary introReject = HttpResponseSummary.FromJson(HttpStatusCode.Unauthorized, $"{{\"status\":\"reject, {error}\"}}", dict);
        SimpleHttpProtocolParser.Write(client.GetStream(), introReject);
        client.GetStream().Flush();
    }
    static void SendAcceptRole(TcpClient client, string requestId)
    {
        Dictionary<string, string> dict = new Dictionary<string, string>();
        dict["requestId"] = requestId;
        HttpResponseSummary introAccept = HttpResponseSummary.FromJson(HttpStatusCode.OK, "{\"status\":\"OK\"}", dict);
        SimpleHttpProtocolParser.Write(client.GetStream(), introAccept);
        client.GetStream().Flush();
    }

    static void Main(string[] args)
    {
        Console.WriteLine("                __/___            ");
        Console.WriteLine("          _____/______|           ");
        Console.WriteLine("  _______/_____\\_______\\_____   ");
        Console.WriteLine("  \\  Lifeboat    < < <       |   ");
        Console.WriteLine("~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~");

        if (!HandleCommandLineArgs(args, out int pid, out int port))
            return;

        BindToTargetProcess(pid);

        HandleConnections(port);
    }

    public static void BindToTargetProcess(int targetProcessId)
    {
        try
        {
            // Attach to the target process.
            Process targetProcess = Process.GetProcessById(targetProcessId);

            // Create a thread to monitor the target process.
            Thread monitoringThread = new Thread(() =>
            {
                // Wait for the target process to exit.
                targetProcess.WaitForExit();

                // The target process has exited, so exit the current process.
                Environment.Exit(0);
            });

            // Set the thread as a background thread so that it exits when the main thread exits.
            monitoringThread.IsBackground = true;

            // Start monitoring the target process.
            monitoringThread.Start();
        }
        catch (ArgumentException)
        {
            Console.WriteLine($"Process with PID {targetProcessId} not found.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error binding to target process: {ex.Message}");
        }
    }


    public static void HandleConnections(int port)
    {
        int stage = 0;
        void Log(string msg)
        {
            Console.WriteLine($"[{port}][{stage}] " + msg);
        }

        TcpListener listener = new TcpListener(IPAddress.Any, port);
        listener.Start();

        // The current diver. It may disconnect and reconnect (e.g. after a stream error) at any time,
        // so every new connection is checked: a diver introduction replaces the current diver, anything
        // else is a client which is linked to whatever diver is current when it sends a request.
        DiverConnection currentDiver = null;
        object stateLock = new object();
        List<ClientConnection> clients = new List<ClientConnection>();

        Log("Waiting for diver...");
        while (true)
        {
            TcpClient accepted = listener.AcceptTcpClient();
            Log($"New connection: {accepted.Client.RemoteEndPoint}");
            // Classify each connection on its own task so a slow/idle connection can't block accepting others.
            Task.Run(() => HandleNewConnection(accepted));
        }

        void HandleNewConnection(TcpClient connection)
        {
            HttpRequestSummary firstMsg;
            try
            {
                firstMsg = SimpleHttpProtocolParser.ReadRequest(connection.GetStream(), CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log($"Connection closed prematurely: {ex.Message}");
                connection.Close();
                return;
            }
            if (firstMsg == null)
            {
                Log("Connection closed prematurely");
                connection.Close();
                return;
            }

            bool isDiverIntro = firstMsg.Url == "/proxy_intro" && firstMsg.BodyString == "{\"role\":\"diver\"}";
            if (isDiverIntro)
            {
                string id = firstMsg.QueryString.Get("requestId") ?? "999";
                lock (stateLock)
                {
                    if (currentDiver != null && currentDiver.Alive)
                        Log("A diver introduced itself while another one is connected. Replacing the old one.");
                    SendAcceptRole(connection, id);
                    stage++;
                    currentDiver = new DiverConnection(connection);
                }
                Log($" ~~~~> Diver Found: {connection.Client.RemoteEndPoint} <~~~~~");
                return;
            }

            if (firstMsg.Url == "/proxy_intro")
            {
                // Unknown role
                string id = firstMsg.QueryString.Get("requestId") ?? "999";
                SendRejectRole(connection, id, "Unknown role");
                connection.Close();
                return;
            }

            // A regular client
            var clientCon = new ClientConnection(connection, firstMsg, () => { lock (stateLock) return currentDiver; });
            lock (stateLock)
            {
                clients = clients.Where(c => c.Alive).ToList();
                clients.Add(clientCon);
                Log($"Client linked. Live clients: {clients.Count}. Diver connected: {currentDiver?.Alive ?? false}");
            }
        }
    }
}
