using System.Collections.Specialized;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Callbacks;
using ScubaDiver.API.Protocol.SimpleHttp;
using ScubaDiver.API.Utils;

namespace ScubaDiver.API
{
    /// <summary>
    /// The reverse communicator is used by the Diver to communicate back with its controller regarding callbacks invocations
    /// </summary>
    public class ReverseCommunicator
    {
        readonly object _withErrors = NewtonsoftProxy.JsonSerializerSettingsWithErrors;

        private readonly string _hostname;
        private readonly int _port;

        public ReverseCommunicator(string hostname, int port)
        {
            _hostname = hostname;
            _port = port;
        }
        public ReverseCommunicator(IPAddress ipa, int port) : this(ipa.ToString(), port) {}
        public ReverseCommunicator(IPEndPoint ipe) : this(ipe.Address, ipe.Port) {}

        private string SendRequest(string path, string jsonBody = null)
        {
            using TcpClient client = new();
            client.Connect(_hostname, _port);
            client.ReceiveTimeout = 100_000;
            NetworkStream stream = client.GetStream();
            SimpleHttpProtocolParser.WriteRequest(stream, HttpRequestSummary.FromJson(path, new NameValueCollection(), jsonBody));
            return SimpleHttpProtocolParser.ReadResponse(stream, CancellationToken.None).BodyString;
        }

        public bool CheckIfAlive()
        {
            try
            {
                var resJson = SendRequest("ping");
                if (resJson == null)
                    return false;
                return resJson.Contains("pong");
            }
            catch
            {
                return false;
            }
        }

        public InvocationResults InvokeEventCallback(int token, string stackTrace, int threadId,
            ObjectOrRemoteAddress retValue,
            params ObjectOrRemoteAddress[] args)
        {
            CallbackInvocationRequest invocReq = new()
            {
                StackTrace = stackTrace,
                Token = token,
                ThreadID = threadId,
                RetValue = retValue,
                Parameters = args.ToList()
            };
            var requestJsonBody = JsonConvert.SerializeObject(invocReq);

            var resJson = SendRequest("invoke_callback", requestJsonBody);

            if (resJson.Contains("\"error\":"))
            {
                return null;
            }

            InvocationResults res = JsonConvert.DeserializeObject<InvocationResults>(resJson, _withErrors);
            return res;
        }

        public HookResponse InvokeHookCallback(int token, string stackTrace, int threadId,
            ObjectOrRemoteAddress retValue,
            params ObjectOrRemoteAddress[] args)
        {
            CallbackInvocationRequest invocReq = new()
            {
                StackTrace = stackTrace,
                Token = token,
                ThreadID = threadId,
                RetValue = retValue,
                Parameters = args.ToList()
            };
            var requestJsonBody = JsonConvert.SerializeObject(invocReq);

            var resJson = SendRequest("invoke_hook_callback", requestJsonBody);

            if (resJson.Contains("\"error\":"))
            {
                return null;
            }

            HookResponse res = JsonConvert.DeserializeObject<HookResponse>(resJson, _withErrors);
            return res;
        }
    }
}
