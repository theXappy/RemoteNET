using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using ScubaDiver.API;
using System.Threading;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Callbacks;
using ScubaDiver.API.Interactions.Client;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;
using Exception = System.Exception;

namespace ScubaDiver
{
    public abstract partial class DiverBase : IDisposable
    {
        // Clients Tracking
        public object _registeredPidsLock = new();
        public List<int> _registeredPids = new();

        // HTTP Responses fields
        protected readonly Dictionary<string, Func<ScubaDiverMessage, string>> _responseBodyCreators;
        private IRequestsListener _listener;

        // Hooks Tracking
        protected bool _monitorEndpoints = true;
        private int _nextAvailableCallbackToken;
        protected readonly ConcurrentDictionary<int, RegisteredManagedMethodHookInfo> _remoteHooks;
        // Hook clients that stopped answering. Their hooks call the original function right away until the
        // endpoints monitor uninstalls them (reaching a dead client takes seconds per call).
        private readonly ConcurrentDictionary<IPEndPoint, bool> _deadHookClients = new();
        protected readonly HookingCenter _hookingCenter;

        /// <summary>
        /// Clients must send this with every request but /ping. Null turns the check off.
        /// </summary>
        public string Token { get; set; }

        public DiverBase(IRequestsListener listener)
        {
            _listener = listener;
            _hookingCenter = new HookingCenter();
            _responseBodyCreators = new Dictionary<string, Func<ScubaDiverMessage, string>>()
            {
                // Divert maintenance
                {"/ping", MakePingResponse},
                {"/die", MakeDieResponse},
                {"/register_client", MakeRegisterClientResponse},
                {"/unregister_client", MakeUnregisterClientResponse},
                {"/help", MakeHelpResponse},
                {"/launch_debugger", MakeLaunchDebuggerResponse},
                // DLL Injection
                {"/inject_assembly", MakeInjectAssemblyResponse},
                {"/inject_dll", MakeInjectDllResponse},
                // Dumping
                {"/domains", MakeDomainsResponse},
                {"/heap", MakeHeapResponse},
                {"/types", MakeTypesResponse},
                {"/type", MakeTypeResponse},
                // Remote Object API
                {"/object", MakeObjectResponse},
                {"/create_object", MakeCreateObjectResponse},
                {"/invoke", MakeInvokeResponse},
                {"/get_field", MakeGetFieldResponse},
                {"/set_field", MakeSetFieldResponse},
                {"/unpin", MakeUnpinResponse},
                {"/get_item", MakeArrayItemResponse},
                // Hooking
                {"/hook_method", MakeHookMethodResponse},
                {"/unhook_method", MakeUnhookMethodResponse},
                // Custom Functions
                {"/register_custom_function", MakeRegisterCustomFunctionResponse},
            };
            AddInspectionCommands();
            _remoteHooks = new ConcurrentDictionary<int, RegisteredManagedMethodHookInfo>();
        }

        private string MakeHelpResponse(ScubaDiverMessage arg)
        {
            var possibleCommands = _responseBodyCreators.Keys.ToList();
            possibleCommands.Sort();
            return JsonConvert.SerializeObject(possibleCommands);
        }

        public virtual void Start()
        {
            Logger.Debug("[DiverBase] Start() -- entering");
            _listener.RequestReceived += HandleDispatchedRequest;
            _listener.Start();
            Logger.Debug("[DiverBase] Start() -- returning");
        }
        protected virtual void CallbacksEndpointsMonitor()
        {
            while (_monitorEndpoints)
            {
                Thread.Sleep(TimeSpan.FromSeconds(1));
                DropHooksOfDeadClients();
            }
        }

        /// <summary>
        /// Uninstalls the hooks of clients that went away without unhooking (e.g. a killed rnet-trace). Without
        /// this, every later call to a hooked function would still try to reach the dead client.
        /// Each client is checked once, however many hooks it has.
        /// </summary>
        protected void DropHooksOfDeadClients()
        {
            foreach (IPEndPoint endpoint in _remoteHooks.Values.Select(h => h.Endpoint).Distinct().ToList())
            {
                bool alive = !_deadHookClients.ContainsKey(endpoint) && new ReverseCommunicator(endpoint).CheckIfAlive();
                if (alive)
                    continue;

                List<int> tokens = _remoteHooks.Where(kvp => kvp.Value.Endpoint.Equals(endpoint)).Select(kvp => kvp.Key).ToList();
                Logger.Debug($"[DiverBase] Hook client at {endpoint} is gone. Removing its {tokens.Count} hooks.");
                foreach (int token in tokens)
                {
                    if (_remoteHooks.TryRemove(token, out RegisteredManagedMethodHookInfo info))
                        _hookingCenter.UnregisterHookAndUninstall(info.UniqueHookId, token);
                }
                // A later client may get the same port.
                _deadHookClients.TryRemove(endpoint, out _);
            }
        }

        #region Helpers
        protected Assembly InitNewtonsoftJson()
        {
            // This will trigger our resolver to either get a pre-loaded Newtonsoft.Json version
            // (used by our target) or, if not found, load our own dll.
            Assembly ass = Assembly.Load(new AssemblyName("Newtonsoft.Json"));
            NewtonsoftProxy.Init(ass);
            return ass;
        }

        public string QuickError(string error)
        {
            string stackTrace = (new StackTrace(true)).ToString();
            DiverError errResults = new(error, stackTrace);
            return JsonConvert.SerializeObject(errResults);
        }

        public string QuickError(Exception ex)
        {
            DiverError errResults = CreateDiverError(ex);
            return JsonConvert.SerializeObject(errResults);
        }

        public string QuickError(string error, Exception ex)
        {
            DiverError errResults = CreateDiverError(ex, error);
            return JsonConvert.SerializeObject(errResults);
        }

        protected static DiverError CreateDiverError(Exception ex, string errorOverride = null)
        {
            // Report what the called method threw, not that reflection was used to call it
            while (ex is TargetInvocationException && ex.InnerException != null)
            {
                ex = ex.InnerException;
                errorOverride ??= $"{ex.GetType().FullName}: {ex.Message}";
            }
            string error = errorOverride ?? ex?.Message;
            string stackTrace = ex?.StackTrace ?? (new StackTrace(true)).ToString();
            DiverError errResults = new(error, stackTrace);
            if (ex is ReflectionTypeLoadException rtlEx && rtlEx.LoaderExceptions != null)
            {
                errResults.LoaderExceptions = rtlEx.LoaderExceptions
                    .Where(loaderException => loaderException != null)
                    .Select(loaderException => CreateDiverError(loaderException))
                    .ToArray();
            }

            return errResults;
        }

        #endregion

        #region HTTP Dispatching

        private void HandleDispatchedRequest(object obj, ScubaDiverMessage request)
        {
            if (Token != null && request.UrlAbsolutePath != "/ping" &&
                !DiverTokens.Matches(Token, request.QueryString.Get(DiverTokens.QueryParameter)))
            {
                request.ResponseSender(QuickError("Unauthorized: missing or wrong token"));
                return;
            }

            // Check if the "debug" query parameter is set. If so, launch the debugger
            if (request.QueryString.Get("debug") == "1")
            {
                Logger.Debug("[DiverBase] Debugging enabled");
                Debugger.Launch();
            }

            Stopwatch sw = Stopwatch.StartNew();
            string body;
            if (_responseBodyCreators.TryGetValue(request.UrlAbsolutePath, out Func<ScubaDiverMessage, string> respBodyGenerator))
            {
                try
                {
                    body = respBodyGenerator(request);
                }
                catch (Exception ex)
                {
                    body = QuickError(ex);
                }
            }
            else
            {
                body = QuickError("Unknown Command");
            }
            sw.Stop();

            request.ResponseSender(body);
        }
        #endregion

        #region DLL Injecion Handler

        protected abstract string MakeInjectDllResponse(ScubaDiverMessage req);
        protected virtual string MakeInjectAssemblyResponse(ScubaDiverMessage req)
        {
            string dllPath = req.QueryString.Get("dll_path");
            try
            {
                var asm = Assembly.LoadFile(dllPath);
                // We must request all Types or otherwise the Type object won't be created
                // (I think there's some lazy initialization behind the scenes)
                var allTypes = asm.GetTypes();
                // This will prevent the compiler from removing the above lines because of "unused code"
                GC.KeepAlive(allTypes);

                // ClrMD must take a new snapshot to see our new assembly
                RefreshRuntime();

                return "{\"status\":\"dll loaded\"}";
            }
            catch (Exception ex)
            {
                return QuickError(ex);
            }
        }

        protected abstract void RefreshRuntime();

        #endregion


        protected string MakeUnhookMethodResponse(ScubaDiverMessage arg)
        {
            string tokenStr = arg.QueryString.Get("token");
            if (tokenStr == null || !int.TryParse(tokenStr, out int token))
            {
                return QuickError("Missing parameter 'address'");
            }
            Logger.Debug($"[DiverBase][MakeUnhookMethodResponse] Called! Token: {token}");

            if (_remoteHooks.TryRemove(token, out RegisteredManagedMethodHookInfo rmhi))
            {
                // Unregister from HookingCenter (it will handle Harmony unhooking if needed)
                _hookingCenter.UnregisterHookAndUninstall(rmhi.UniqueHookId, token);
                return "{\"status\":\"OK\"}";
            }

            Logger.Debug($"[DiverBase][MakeUnhookMethodResponse] Unknown token for event callback subscription. Token: {token}");
            return QuickError("Unknown token for event callback subscription");
        }
        protected string MakeHookMethodResponse(ScubaDiverMessage arg)
        {
            Logger.Debug("[DiverBase] Got Hook Method request!");
            if (string.IsNullOrEmpty(arg.Body))
                return QuickError("Missing body");

            var request = JsonConvert.DeserializeObject<FunctionHookRequest>(arg.Body);
            if (request == null)
                return QuickError("Failed to deserialize body");

            if (!IPAddress.TryParse(request.IP, out IPAddress ipAddress))
                return QuickError("Failed to parse IP address. Input: " + request.IP);

            int port = request.Port;
            IPEndPoint endpoint = new IPEndPoint(ipAddress, port);
            Logger.Debug($"[DiverBase][MakeHookMethodResponse] Hook Method request - endpoint: {endpoint}");

            return HookFunctionWrapper(request, endpoint);
        }

        private string HookFunctionWrapper(FunctionHookRequest req, IPEndPoint endpoint)
        {
            // We're all good regarding the signature!
            // assign subscriber unique id
            int token = AssignCallbackToken();
            Logger.Debug($"[DiverBase] Hook Method - Assigned Token: {token}");
            Logger.Debug($"[DiverBase] Hook Method - endpoint: {endpoint}");
            Logger.Debug($"[DiverBase] Hook Method - Instance Address: {req.InstanceAddress:X}");

            // Generate unique hook ID for this method+position combination
            string uniqueHookId = GenerateHookId(req);

            // Preparing a proxy method that Harmony will invoke
            // Note: Instance filtering is handled by HookingCenter, not here
            HarmonyWrapper.HookCallback patchCallback = (object obj, object[] args, ref object retValue) =>
            {
                object[] parameters = new object[args.Length + 1];
                parameters[0] = obj;
                Array.Copy(args, 0, parameters, 1, args.Length);

                // The client is gone and its hooks are about to be removed: behave as if the function wasn't hooked.
                if (_deadHookClients.ContainsKey(endpoint))
                    return true;

                // Shift control to remote hook (Other process)
                HookResponse res;
                try
                {
                    res = InvokeHookCallback(endpoint, token, new StackTrace().ToString(), retValue, parameters: parameters);
                }
                catch (Exception ex)
                {
                    // Let the target's function run as if it wasn't hooked.
                    Logger.Debug($"[DiverBase] Hook callback for token {token} failed, calling the original. Error: {ex}");
                    // If the client can't be connected to at all (e.g. it was killed without unhooking), skip it from
                    // now on instead of waiting for every call to fail.
                    if (IsConnectionFailure(ex))
                        _deadHookClients[endpoint] = true;
                    return true;
                }

                // Remote hook returned, examine its return value.
                bool skipOriginal = res.SkipOriginal;

                // Only resolve the return value if we're actually skipping the original method.
                // If skipOriginal is False, the original method will execute and provide its own return value,
                // so any return value from the hook should be ignored.
                if (skipOriginal && res.ReturnValue != null)
                {
                    retValue = ResolveHookReturnValue(res.ReturnValue);
                }

                // Silly mix up...
                bool callOriginal = !skipOriginal;
                return callOriginal;
            };

            Logger.Debug($"[DiverBase] Hooking function {req.MethodName}...");
            
            try
            {
                // Register this callback with the hooking center
                // It will handle installing the Harmony hook if this is the first registration
                _hookingCenter.RegisterHookAndInstall(
                    uniqueHookId, 
                    req.InstanceAddress, 
                    patchCallback, 
                    token,
                    unifiedCallback => HookFunction(req, unifiedCallback),
                    ResolveInstanceAddress);
            }
            catch (Exception ex)
            {
                // Hooking failed so we cleanup the Hook Info we inserted beforehand 
                _remoteHooks.TryRemove(token, out _);
                _hookingCenter.UnregisterHookAndUninstall(uniqueHookId, token);

                Logger.Debug($"[DiverBase] Failed to hook func {req.MethodName}. Exception: {ex}");
                return QuickError($"Failed insert the hook for the function. HarmonyWrapper.AddHook failed. Exception: {ex}", ex);
            }

            Logger.Debug($"[DiverBase] Hooked func {req.MethodName}!");

            // Keeping all hooking information aside so we can unhook later.
            _remoteHooks[token] = new RegisteredManagedMethodHookInfo()
            {
                Endpoint = endpoint,
                RegisteredProxy = patchCallback,
                UniqueHookId = uniqueHookId
            };

            EventRegistrationResults erResults = new() { Token = token };
            return JsonConvert.SerializeObject(erResults);
        }

        private static bool IsConnectionFailure(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e is System.Net.Sockets.SocketException || e is System.Net.Http.HttpRequestException)
                    return true;
                if (e is AggregateException ae && ae.InnerExceptions.Any(IsConnectionFailure))
                    return true;
            }
            return false;
        }

        private string GenerateHookId(FunctionHookRequest req)
        {
            if (!string.IsNullOrEmpty(req.DecoratedName))
                return $"{req.TypeFullName}:{req.DecoratedName}:{req.HookPosition}";
            string paramsList = string.Join(";", req.ParametersTypeFullNames ?? new List<string>());
            return $"{req.TypeFullName}:{paramsList}:{req.MethodName}:{req.HookPosition}";
        }

        protected abstract ulong ResolveInstanceAddress(object instance);

        public abstract object ResolveHookReturnValue(ObjectOrRemoteAddress oora);

        public int AssignCallbackToken() => Interlocked.Increment(ref _nextAvailableCallbackToken);

        protected abstract Action HookFunction(FunctionHookRequest req, HarmonyWrapper.HookCallback patchCallback);

        protected abstract ObjectOrRemoteAddress InvokeEventCallback(IPEndPoint callbacksEndpoint, int token, string stackTrace, object retValue, params object[] parameters);
        protected abstract HookResponse InvokeHookCallback(IPEndPoint callbacksEndpoint, int token, string stackTrace, object retValue, params object[] parameters);



        #region Ping Handler

        private string MakePingResponse(ScubaDiverMessage arg)
        {
            return "{\"status\":\"pong\"}";
        }

        #endregion

        #region Client Registration Handlers
        private string MakeRegisterClientResponse(ScubaDiverMessage arg)
        {
            string pidString = arg.QueryString.Get("process_id");
            if (pidString == null || !int.TryParse(pidString, out int pid))
            {
                return QuickError("Missing parameter 'process_id'");
            }
            lock (_registeredPidsLock)
            {
                _registeredPids.Add(pid);
            }
            Logger.Debug("[DiverBase] New client registered. ID = " + pid);
            return "{\"status\":\"OK\"}";
        }
        private string MakeUnregisterClientResponse(ScubaDiverMessage arg)
        {
            string pidString = arg.QueryString.Get("process_id");
            if (pidString == null || !int.TryParse(pidString, out int pid))
            {
                return QuickError("Missing parameter 'process_id'");
            }
            bool removed;
            int remaining;
            lock (_registeredPidsLock)
            {
                removed = _registeredPids.Remove(pid);
                remaining = _registeredPids.Count;
            }
            Logger.Debug("[DiverBase] Client unregistered. ID = " + pid);

            UnregisterClientResponse ucResponse = new()
            {
                WasRemvoed = removed,
                OtherClientsAmount = remaining
            };

            return JsonConvert.SerializeObject(ucResponse);
        }

        #endregion

        #region Debugger Handler

        private string MakeLaunchDebuggerResponse(ScubaDiverMessage arg)
        {
            try
            {
                Debugger.Launch();
                return "{\"status\":\"debugger launched\"}";
            }
            catch (Exception ex)
            {
                return QuickError(ex);
            }
        }

        #endregion

        protected abstract string MakeDomainsResponse(ScubaDiverMessage req);
        protected abstract string MakeTypesResponse(ScubaDiverMessage req);
        protected abstract string MakeTypeResponse(ScubaDiverMessage req);
        protected abstract string MakeHeapResponse(ScubaDiverMessage arg);
        protected abstract string MakeObjectResponse(ScubaDiverMessage arg);
        protected abstract string MakeCreateObjectResponse(ScubaDiverMessage arg);
        protected abstract string MakeInvokeResponse(ScubaDiverMessage arg);
        protected abstract string MakeGetFieldResponse(ScubaDiverMessage arg);
        protected abstract string MakeSetFieldResponse(ScubaDiverMessage arg);
        protected abstract string MakeArrayItemResponse(ScubaDiverMessage arg);
        protected abstract string MakeUnpinResponse(ScubaDiverMessage arg);
        protected abstract string MakeRegisterCustomFunctionResponse(ScubaDiverMessage arg);

        private string MakeDieResponse(ScubaDiverMessage req)
        {
            Logger.Debug("[DiverBase] Die command received");
            bool forceKill = req.QueryString.Get("force")?.ToUpper() == "TRUE";
            lock (_registeredPidsLock)
            {
                if (_registeredPids.Count > 0 && !forceKill)
                {
                    Logger.Debug("[DiverBase] Die command failed - More clients exist.");
                    return "{\"status\":\"Error more clients remaining. You can use the force=true argument to ignore this check.\"}";
                }
            }

            Logger.Debug("[DiverBase] Die command accepted.");
            _listener.Stop();
            return "{\"status\":\"Goodbye\"}";
        }


        public virtual void Dispose()
        {
            _listener.Stop();
            _listener.RequestReceived -= HandleDispatchedRequest;
            _listener.Dispose();
        }

        public void WaitForExit() => _listener.WaitForExit();
    }


}