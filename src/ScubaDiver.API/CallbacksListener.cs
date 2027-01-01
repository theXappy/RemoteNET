using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ScubaDiver.API.Hooking;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Callbacks;
using ScubaDiver.API.Protocol.SimpleHttp;
using ScubaDiver.API.Utils;
using static ScubaDiver.API.DiverCommunicator;

namespace ScubaDiver.API
{
    /// <summary>
    /// Listens for 'callbacks' invocations from the Diver - Callbacks for remote events and remote hooked functions
    /// </summary>
    public class CallbacksListener
    {
        private TcpListener _listener = null;

        public IPAddress IP { get; private set; }
        public int Port { get; private set; }
        readonly object _withErrors = NewtonsoftProxy.JsonSerializerSettingsWithErrors;
        private readonly Dictionary<int, LocalEventCallback> _tokensToEventHandlers = new();
        private readonly Dictionary<LocalEventCallback, int> _eventHandlersToToken = new();

        private readonly Dictionary<int, Tuple<LocalHookCallback, MethodBase>> _tokensToHookCallbacks = new();
        private readonly Dictionary<LocalHookCallback, int> _hookCallbacksToTokens = new();

        DiverCommunicator _communicator;

        public CallbacksListener(DiverCommunicator communicator)
        {
            _communicator = communicator;
        }

        public bool IsOpen { get; private set; }
        public bool HasActiveHooks => _tokensToEventHandlers.Count > 0 || _tokensToHookCallbacks.Count > 0;

        public void Open(IPAddress address)
        {
            if (IsOpen)
                return;
            _listener = new TcpListener(address, 0);
            _listener.Start();
            (IP, Port) = (address, ((IPEndPoint)_listener.LocalEndpoint).Port);
            TcpListener listener = _listener;
            Task.Factory.StartNew(() => Accept(listener), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            IsOpen = true;
        }

        public void Close()
        {
            if (IsOpen)
            {
                IsOpen = false;
                _listener.Stop();
            }
        }

        private void Accept(TcpListener listener)
        {
            while (true)
            {
                TcpClient diver;
                try
                {
                    diver = listener.AcceptTcpClient();
                }
                catch (Exception) when (!IsOpen || listener != _listener)
                {
                    return; // Closed
                }
                catch (SocketException)
                {
                    continue; // That one call was given up
                }
                Task.Run(() => Answer(diver));
            }
        }

        private void Answer(TcpClient diver)
        {
            using (diver)
            {
                try
                {
                    HttpRequestSummary request = SimpleHttpProtocolParser.ReadRequest(diver.GetStream(), CancellationToken.None);
                    string body = HandleRequest(request);
                    SimpleHttpProtocolParser.WriteResponse(diver.GetStream(), HttpResponseSummary.FromJson(HttpStatusCode.OK, body));
                }
                catch (Exception e)
                {
                    Console.WriteLine("[CallbacksListener] Error when processing a call from the diver! Exception:");
                    Console.WriteLine(e);
                }
            }
        }

        private string HandleRequest(HttpRequestSummary request)
        {
            switch (request.Url)
            {
                case "/ping":
                    return "{\"status\":\"pong\"}";
                case "/invoke_callback":
                    return HandleEventCallback(request.BodyString);
                case "/invoke_hook_callback":
                    return HandleHookCallback(request.BodyString);
                default:
                    Console.WriteLine($"[WARN] Diver tried to trigger an unexpected path: {request.Url}");
                    return JsonConvert.SerializeObject(new DiverError("Unknown path in URL", String.Empty));
            }
        }

        private string HandleEventCallback(string body)
        {
            CallbackInvocationRequest res = JsonConvert.DeserializeObject<CallbackInvocationRequest>(body, _withErrors);
            if (_tokensToEventHandlers.TryGetValue(res.Token, out LocalEventCallback callbackFunction))
            {
                (bool voidReturnType, ObjectOrRemoteAddress callbackRes) = callbackFunction.Invoke(
                                                                                                res.Parameters.ToArray(),
                                                                                                res.RetValue);

                InvocationResults ir = new()
                {
                    VoidReturnType = voidReturnType,
                    ReturnedObjectOrAddress = voidReturnType ? null : callbackRes
                };

                body = JsonConvert.SerializeObject(ir);
            }
            else
            {
                Console.WriteLine($"[WARN] Diver tried to trigger an event callback with unknown token value: {res.Token}");
                Unpin(res);

                // TODO: I'm not sure the usage of 'DiverError' here is good. It's sent from the Communicator's side
                // to the Diver's side...
                DiverError errResults = new("Unknown Token", String.Empty);
                body = JsonConvert.SerializeObject(errResults);
            }

            return body;
        }

        /// <summary>Nobody handles this call, so nobody uses its objects</summary>
        private void Unpin(CallbackInvocationRequest call)
        {
            call.Parameters.ForEach(_communicator.Unpin);
            _communicator.Unpin(call.RetValue);
        }

        private string HandleHookCallback(string body)
        {
            CallbackInvocationRequest invokeRequest = JsonConvert.DeserializeObject<CallbackInvocationRequest>(body, _withErrors);
            if (_tokensToHookCallbacks.TryGetValue(invokeRequest.Token, out var hookAndMethod))
            {
                var hook = hookAndMethod.Item1;
                var methodInfo = hookAndMethod.Item2;

                HookContext hookContext = new(invokeRequest.StackTrace, invokeRequest.ThreadID);

                // Run hook. No results expected directly (it might alter "retValue" or the variables passed as pointers)
                ObjectOrRemoteAddress retValue = invokeRequest.RetValue;


                ObjectOrRemoteAddress instance = ObjectOrRemoteAddress.Null;
                IEnumerable<ObjectOrRemoteAddress> args = invokeRequest.Parameters;
                instance = invokeRequest.Parameters.FirstOrDefault();
                args = invokeRequest.Parameters.Skip(1);

                try
                {
                    hook.Invoke(
                        hookContext,
                        instance,
                        args.ToArray(),
                        ref retValue);
                }
                catch (Exception e)
                {
                    // The target's thread is waiting for this answer: report the error here and let the original
                    // function run, instead of leaving the request unanswered.
                    Console.WriteLine($"[CallbacksListener] Hook callback for {methodInfo?.Name} threw, the original runs. Exception:");
                    Console.WriteLine(e);
                    hookContext.skipOriginal = false;
                    retValue = invokeRequest.RetValue;
                }

                // Report back whether to call the original function or no (Harmony wants this as the return value)
                HookResponse hookResponse = new()
                {
                    SkipOriginal = hookContext.skipOriginal,
                    ReturnValue = retValue
                };

                body = JsonConvert.SerializeObject(hookResponse);
            }
            else
            {
                Console.WriteLine($"[WARN] Diver tried to trigger a hook callback with unknown token value: {invokeRequest.Token}");
                Unpin(invokeRequest);

                // TODO: I'm not sure the usage of 'DiverError' here is good. It's sent from the Communicator's side
                // to the Diver's side...
                DiverError errResults = new("Unknown Token", String.Empty);
                body = JsonConvert.SerializeObject(errResults);
            }

            return body;
        }

        public void EventSubscribe(LocalEventCallback callback, int token)
        {
            _tokensToEventHandlers[token] = callback;
            _eventHandlersToToken[callback] = token;
        }

        public int EventUnsubscribe(LocalEventCallback callback)
        {
            if (_eventHandlersToToken.TryGetValue(callback, out int token))
            {
                _tokensToEventHandlers.Remove(token);
                _eventHandlersToToken.Remove(callback);
                return token;
            }
            else
            {
                throw new Exception($"[CallbackListener] EventUnsubscribe TryGetValue failed :(((((((((((((((");
            }
        }

        public void HookSubscribe(LocalHookCallback callback, MethodBase mi, int token)
        {
            _tokensToHookCallbacks[token] = new Tuple<LocalHookCallback, MethodBase>(callback, mi);
            _hookCallbacksToTokens[callback] = token;
        }

        public int HookUnsubscribe(LocalHookCallback callback)
        {
            if (_hookCallbacksToTokens.TryGetValue(callback, out int token))
            {
                _tokensToHookCallbacks.Remove(token);
                _hookCallbacksToTokens.Remove(callback);
                return token;
            }
            else
            {
                throw new Exception($"[CallbackListener] HookUnsubscribe TryGetValue failed :(((((((((((((((");
            }
        }
    }
}
