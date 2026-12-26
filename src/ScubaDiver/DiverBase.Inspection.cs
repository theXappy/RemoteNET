using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Callbacks;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;

namespace ScubaDiver
{
    /// <summary>
    /// Client sessions, and hooks that work without a round trip to the client: observers and rules
    /// </summary>
    public abstract partial class DiverBase
    {
        public const int ProtocolVersion = 2;
        private const int MaxQueuedCalls = 20_000;
        private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(60);

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        /// <summary>The session whose request runs target code on this thread, if any</summary>
        [ThreadStatic] protected static string CurrentCaller;
        /// <summary>Set while our own hook code runs, so target code it triggers isn't recorded</summary>
        [ThreadStatic] private static bool _insideHook;
        [ThreadStatic] private static List<OpenCall> _openCalls;

        private sealed class OpenCall
        {
            public Observer Observer;
            public long StartTimestamp;
            public CallRecord Record;
            /// <summary>The same for all records of one actual call, which can have several observers</summary>
            public int Call;
        }

        private sealed class Hook
        {
            public string Id;
            public int Token;
        }

        private sealed class Observer
        {
            public int Token;
            public ClientSession Session;
            public string Method;
            public List<string> Capture;
            public bool StackTraces;
        }

        protected sealed class ClientSession
        {
            public string Id;
            public long LastSeen = Stopwatch.GetTimestamp();
            public readonly ConcurrentQueue<CallRecord> Calls = new();
            public readonly ManualResetEventSlim CallsArrived = new(false);
            public int Queued;
            public long Dropped;
            public long Sequence;
            internal readonly ConcurrentDictionary<int, object> Hooks = new();
        }

        private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
        private Timer _sessionsTimer;

        private void AddInspectionCommands()
        {
            _responseBodyCreators["/hello"] = _ => JsonConvert.SerializeObject(new HelloResponse
            {
                ProtocolVersion = ProtocolVersion,
                Runtime = InspectionRuntimeName,
                RuntimeVersion = Environment.Version.ToString(),
                Is64Bit = Environment.Is64BitProcess,
                ProcessId = Process.GetCurrentProcess().Id,
                Features = _responseBodyCreators.Keys.Select(k => k.TrimStart('/')).ToList()
            });
            Handle<SessionRequest>("/session_ping", _ => Ok);
            Handle<SessionRequest>("/session_end", req =>
            {
                if (_sessions.TryRemove(req.Session, out ClientSession session))
                    End(session);
                return Ok;
            });
            Handle<FindObjectsRequest>("/find_objects", FindObjects);
            Handle<ObjectsRequest>("/hold", Hold);
            Handle<ObjectsRequest>("/release", req => { Release(req); return Ok; });
            Handle<ObjectsRequest>("/pin_objects", PinObjects);
            Handle<ReadMembersRequest>("/read_members", ReadMembers);
            Handle<WriteMemberRequest>("/write_member", WriteMember);
            Handle<ReadItemsRequest>("/read_items", ReadItems);
            Handle<CallRequest>("/call", req => RunAsCaller(req.Session, () => Call(req)));
            Handle<ObserveRequest>("/observe", Observe);
            Handle<TokensRequest>("/unhook", Unhook);
            Handle<PollCallsRequest>("/poll_calls", PollCalls);
            Handle<AddRuleRequest>("/add_rule", AddRule);

            _sessionsTimer = new Timer(_ => EndAbandonedSessions(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        private static readonly Dictionary<string, string> Ok = new() { ["status"] = "OK" };

        private void Handle<TRequest>(string path, Func<TRequest, object> handler) where TRequest : SessionRequest
        {
            _responseBodyCreators[path] = message =>
            {
                if (string.IsNullOrEmpty(message.Body))
                    return QuickError("Missing body");
                TRequest request = JsonConvert.DeserializeObject<TRequest>(message.Body);
                if (string.IsNullOrEmpty(request?.Session))
                    return QuickError("Missing session");
                SessionOf(request);
                return JsonConvert.SerializeObject(handler(request));
            };
        }

        #region Differences between runtimes

        protected abstract string InspectionRuntimeName { get; }
        protected abstract FindObjectsResponse FindObjects(FindObjectsRequest request);
        protected abstract object Hold(ObjectsRequest request);
        protected abstract void Release(ObjectsRequest request);
        protected abstract object PinObjects(ObjectsRequest request);
        protected abstract void ReleaseAll(string session);
        protected virtual ReadMembersResponse ReadMembers(ReadMembersRequest request) => throw NotForThisRuntime();
        protected virtual MemberValue WriteMember(WriteMemberRequest request) => throw NotForThisRuntime();
        protected virtual ReadItemsResponse ReadItems(ReadItemsRequest request) => throw NotForThisRuntime();
        protected abstract ValueInfo Call(CallRequest request);
        /// <summary>Describes a value without running target code</summary>
        protected abstract ValueInfo Describe(object value);
        /// <summary>Reads a path like "this.Name" during a call</summary>
        protected abstract object ReadPath(string path, object instance, object[] args);
        /// <summary>Turns a value from the client into one the hooked method can return</summary>
        protected abstract object ToResult(ObserveTarget method, ValueInfo value);
        protected abstract ulong AddressForHook(ValueInfo instance);
        /// <returns>Why this method shouldn't be hooked, or null</returns>
        protected virtual string RiskOfHooking(ObserveTarget method) => null;
        /// <returns>False when a hook only sees the start of this method (managed constructors)</returns>
        protected virtual bool CanHookReturn(ObserveTarget method) => true;

        private NotSupportedException NotForThisRuntime() => new($"Not supported on {InspectionRuntimeName} targets");

        #endregion

        #region Sessions

        protected ClientSession SessionOf(SessionRequest request)
        {
            ClientSession session = _sessions.GetOrAdd(request.Session, id => new ClientSession { Id = id });
            Interlocked.Exchange(ref session.LastSeen, Stopwatch.GetTimestamp());
            return session;
        }

        private void EndAbandonedSessions()
        {
            foreach (ClientSession session in _sessions.Values)
            {
                double seconds = (Stopwatch.GetTimestamp() - Interlocked.Read(ref session.LastSeen)) / (double)Stopwatch.Frequency;
                if (seconds > SessionTimeout.TotalSeconds && _sessions.TryRemove(session.Id, out _))
                {
                    Logger.Debug($"[DiverBase] Session {session.Id} is gone, releasing what it held");
                    End(session);
                }
            }
        }

        private void End(ClientSession session)
        {
            RemoveHooks(session, session.Hooks.Keys.ToList());
            ReleaseAll(session.Id);
        }

        protected static T RunAsCaller<T>(string session, Func<T> action)
        {
            string previous = CurrentCaller;
            CurrentCaller = session;
            try
            {
                return action();
            }
            finally
            {
                CurrentCaller = previous;
            }
        }

        #endregion

        #region Observers

        private ObserveResponse Observe(ObserveRequest request)
        {
            ClientSession session = SessionOf(request);
            ObserveResponse response = new();
            foreach (ObserveTarget method in request.Methods)
            {
                string risk = null;
                try
                {
                    if (!request.Force)
                        risk = RiskOfHooking(method);
                }
                catch (Exception ex)
                {
                    // One wrong method doesn't stop the others from being observed
                    risk = ex.GetBaseException().Message;
                }
                if (risk != null)
                {
                    response.Results.Add(new ObserveResult { Error = risk });
                    continue;
                }

                Observer observer = new()
                {
                    Token = AssignCallbackToken(),
                    Session = session,
                    Method = $"{method.TypeFullName}.{method.MethodName}|{method.DecoratedName}|{string.Join(",", method.ParametersTypeFullNames ?? new List<string>())}",
                    Capture = request.Capture?.ToList() ?? new List<string>(),
                    StackTraces = request.StackTraces
                };
                try
                {
                    List<Hook> hooks = new();
                    session.Hooks[observer.Token] = hooks;
                    ulong instance = AddressForHook(method.Instance);
                    if (CanHookReturn(method))
                    {
                        // The return is hooked first: a call that starts in between is then only missed, rather than
                        // left open forever.
                        hooks.Add(Install(method.ToHookRequest("Postfix", instance),
                            (object self, object[] args, ref object result) => CallReturned(observer, result)));
                        hooks.Add(Install(method.ToHookRequest("Prefix", instance),
                            (object self, object[] args, ref object result) => CallStarted(observer, self, args, true)));
                    }
                    else
                    {
                        hooks.Add(Install(method.ToHookRequest("Prefix", instance),
                            (object self, object[] args, ref object result) => CallStarted(observer, self, args, false)));
                    }
                    response.Results.Add(new ObserveResult { Token = observer.Token });
                }
                catch (Exception ex)
                {
                    RemoveHooks(session, new[] { observer.Token });
                    response.Results.Add(new ObserveResult { Error = ex.GetBaseException().Message });
                }
            }
            return response;
        }

        private Hook Install(FunctionHookRequest request, HarmonyWrapper.HookCallback callback)
        {
            Hook hook = new() { Id = GenerateHookId(request), Token = AssignCallbackToken() };
            try
            {
                _hookingCenter.RegisterHookAndInstall(hook.Id, request.InstanceAddress, callback, hook.Token,
                    unified => HookFunction(request, unified), ResolveInstanceAddress);
            }
            catch
            {
                _hookingCenter.UnregisterHookAndUninstall(hook.Id, hook.Token);
                throw;
            }
            return hook;
        }

        private object Unhook(TokensRequest request)
        {
            ClientSession session = SessionOf(request);
            RemoveHooks(session, request.Tokens.Count > 0 ? request.Tokens : session.Hooks.Keys.ToList());
            return Ok;
        }

        private void RemoveHooks(ClientSession session, IEnumerable<int> tokens)
        {
            foreach (int token in tokens)
            {
                if (!session.Hooks.TryRemove(token, out object hooks))
                    continue;
                foreach (Hook hook in (List<Hook>)hooks)
                {
                    try
                    {
                        _hookingCenter.UnregisterHookAndUninstall(hook.Id, hook.Token);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"[DiverBase] Failed to remove hook {hook.Id}: {ex}");
                    }
                }
            }
        }

        /// <remarks>Runs on the target's thread. It must never throw into the target's code.</remarks>
        private bool CallStarted(Observer observer, object self, object[] args, bool returnIsHooked)
        {
            if (_insideHook)
                return true;
            _insideHook = true;
            try
            {
                List<OpenCall> open = _openCalls ??= new List<OpenCall>();
                // Another observer of the same method was just told about this very call. When it is this observer
                // again, the method called itself
                int number = open.Count == 0 ? 0 : open[open.Count - 1].Call;
                bool known = open.Count > 0 && open[open.Count - 1].Observer.Method == observer.Method &&
                             !open.Any(c => c.Call == number && c.Observer == observer);
                if (!known)
                    number++;
                CallRecord record = new()
                {
                    Token = observer.Token,
                    Sequence = Interlocked.Increment(ref observer.Session.Sequence),
                    TimeUtcTicks = DateTime.UtcNow.Ticks,
                    ThreadId = GetCurrentThreadId(),
                    Depth = number - 1,
                    CausedBy = CurrentCaller,
                    This = Describe(self),
                    Args = args.Select(Describe).ToList(),
                    StackTrace = observer.StackTraces ? new StackTrace(2).ToString() : null
                };
                foreach (string path in observer.Capture)
                {
                    record.Captured ??= new Dictionary<string, ValueInfo>();
                    try
                    {
                        record.Captured[path] = Describe(ReadPath(path, self, args));
                    }
                    catch (Exception ex)
                    {
                        record.Captured[path] = new ValueInfo { Kind = "error", Encoded = ex.GetBaseException().Message };
                    }
                }

                if (returnIsHooked)
                    open.Add(new OpenCall { Observer = observer, Record = record, Call = number, StartTimestamp = Stopwatch.GetTimestamp() });
                else
                    Enqueue(observer.Session, record);
            }
            catch (Exception ex)
            {
                Logger.Debug("[DiverBase] Failed to record a call: " + ex);
            }
            finally
            {
                _insideHook = false;
            }
            return true;
        }

        private bool CallReturned(Observer observer, object result)
        {
            if (_insideHook || _openCalls == null)
                return true;
            long now = Stopwatch.GetTimestamp();
            _insideHook = true;
            try
            {
                int index = _openCalls.FindLastIndex(c => c.Observer == observer);
                if (index < 0)
                    return true;

                // Calls above ours ended without returning: an exception passed through them. Another observer's record
                // of this very call can also be above ours, and gets its own return.
                OpenCall call = _openCalls[index];
                for (int i = _openCalls.Count - 1; i > index; i--)
                {
                    if (_openCalls[i].Observer.Session != observer.Session || _openCalls[i].Call == call.Call)
                        continue;
                    Enqueue(_openCalls[i].Observer.Session, _openCalls[i].Record);
                    _openCalls.RemoveAt(i);
                }
                _openCalls.RemoveAt(index);

                call.Record.DurationUs = (now - call.StartTimestamp) * 1_000_000.0 / Stopwatch.Frequency;
                call.Record.Returned = true;
                call.Record.Result = Describe(result);
                Enqueue(observer.Session, call.Record);
            }
            catch (Exception ex)
            {
                Logger.Debug("[DiverBase] Failed to record a return: " + ex);
            }
            finally
            {
                _insideHook = false;
            }
            return true;
        }

        private static void Enqueue(ClientSession session, CallRecord record)
        {
            if (Interlocked.Increment(ref session.Queued) > MaxQueuedCalls)
            {
                // The oldest calls go first
                if (session.Calls.TryDequeue(out _))
                    Interlocked.Decrement(ref session.Queued);
                Interlocked.Increment(ref session.Dropped);
            }
            session.Calls.Enqueue(record);
            session.CallsArrived.Set();
        }

        private PollCallsResponse PollCalls(PollCallsRequest request)
        {
            ClientSession session = SessionOf(request);
            if (session.Calls.IsEmpty && request.WaitMs > 0)
            {
                session.CallsArrived.Reset();
                if (session.Calls.IsEmpty)
                    session.CallsArrived.Wait(Math.Min(request.WaitMs, 5000));
            }

            PollCallsResponse response = new();
            while (response.Calls.Count < request.Max && session.Calls.TryDequeue(out CallRecord record))
            {
                Interlocked.Decrement(ref session.Queued);
                response.Calls.Add(record);
            }
            response.Dropped = Interlocked.Read(ref session.Dropped);
            return response;
        }

        #endregion

        #region Rules

        private ObserveResult AddRule(AddRuleRequest request)
        {
            ClientSession session = SessionOf(request);
            string risk = RiskOfHooking(request.Method);
            if (risk != null)
                throw new InvalidOperationException(risk);
            bool skip = request.Action == AddRuleRequest.Skip;
            if (!skip && request.Action != AddRuleRequest.ReplaceResult)
                throw new ArgumentException($"Unknown rule action '{request.Action}'");

            object newResult = request.Result == null ? null : ToResult(request.Method, request.Result);
            List<(string Path, string Op, object Value)> conditions = request.Conditions
                .Select(c => (c.Path, c.Op, c.Value.Kind == ValueInfo.Null ? null : PrimitivesEncoder.Decode(c.Value.Encoded, c.Value.Type)))
                .ToList();

            HarmonyWrapper.HookCallback callback = (object self, object[] args, ref object result) =>
            {
                if (_insideHook)
                    return true;
                _insideHook = true;
                try
                {
                    if (!conditions.All(c => Holds(ReadPath(c.Path, self, args), c.Op, c.Value)))
                        return true;
                    if (request.Result != null)
                        result = newResult;
                    return !skip;
                }
                catch (Exception ex)
                {
                    Logger.Debug("[DiverBase] Rule failed, the call continues unchanged: " + ex);
                    return true;
                }
                finally
                {
                    _insideHook = false;
                }
            };

            ulong instance = AddressForHook(request.Method.Instance);
            Hook hook = Install(request.Method.ToHookRequest(skip ? "Prefix" : "Postfix", instance), callback);
            int token = AssignCallbackToken();
            session.Hooks[token] = new List<Hook> { hook };
            return new ObserveResult { Token = token };
        }

        internal static bool Holds(object actual, string op, object expected)
        {
            if (op == "contains")
                return actual != null && Text(actual).IndexOf(Text(expected), StringComparison.OrdinalIgnoreCase) >= 0;

            int? order = null;
            if (actual == null || expected == null)
            {
                if (actual == null && expected == null)
                    order = 0;
            }
            else if (TryNumber(actual, out double left) && TryNumber(expected, out double right))
            {
                order = left.CompareTo(right);
            }
            else
            {
                order = string.CompareOrdinal(Text(actual), Text(expected));
            }

            return op switch
            {
                "==" => order == 0,
                "!=" => order != 0,
                "<" => order < 0,
                "<=" => order <= 0,
                ">" => order > 0,
                ">=" => order >= 0,
                _ => throw new ArgumentException($"Unknown comparison '{op}'")
            };
        }

        private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

        private static bool TryNumber(object value, out double number)
        {
            number = 0;
            if (value is string || value is char || value is DateTime)
                return false;
            if (value is UIntPtr native)
            {
                number = native.ToUInt64();
                return true;
            }
            try
            {
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        #endregion

        protected static ValueInfo DescribePrimitive(object value)
        {
            const int longest = 4000;
            if (value is string text && text.Length > longest)
            {
                return new ValueInfo
                {
                    Kind = ValueInfo.Primitive,
                    Type = typeof(string).FullName,
                    Encoded = PrimitivesEncoder.Encode(text.Substring(0, longest)),
                    FullLength = text.Length
                };
            }
            return new ValueInfo
            {
                Kind = ValueInfo.Primitive,
                Type = value.GetType().FullName,
                Encoded = PrimitivesEncoder.Encode(value)
            };
        }
    }
}
