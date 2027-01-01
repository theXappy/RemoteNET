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
    /// What the diver keeps for its client, and hooks that work without a round trip to the client: observers and rules
    /// </summary>
    public abstract partial class DiverBase
    {
        public const int ProtocolVersion = 2;
        private const int MaxQueuedCalls = 20_000;

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        /// <summary>Set while a request of the client runs target code on this thread</summary>
        [ThreadStatic] private static bool _calledByClient;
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
            /// <summary>Pinned while it's hooked. 0 for hooks on all instances</summary>
            public ulong Instance;
        }

        private sealed class Observer
        {
            public int Token;
            public string Method;
            public List<string> Capture;
            public bool StackTraces;
            /// <summary>Waiting to be read. Also the lock for the fields below</summary>
            public readonly Queue<CallRecord> Calls = new();
            public long Dropped;
            public bool Removed;
        }

        private long _callSequence;
        private readonly ConcurrentDictionary<int, List<Hook>> _hooks = new();
        private readonly ConcurrentDictionary<int, Observer> _observers = new();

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
            Handle<FindObjectsRequest>("/find_objects", FindObjects);
            Handle<UnpinRequest>("/unpin_many", req =>
            {
                foreach (ulong address in req.Addresses)
                    Unpin(address);
                return Ok;
            });
            Handle<ReadMembersRequest>("/read_members", ReadMembers);
            Handle<ReadItemsRequest>("/read_items", ReadItems);
            Handle<ObserveRequest>("/observe", Observe);
            Handle<TokensRequest>("/unhook", Unhook);
            Handle<PollCallsRequest>("/poll_calls", PollCalls);
            Handle<AddRuleRequest>("/add_rule", AddRule);
        }

        private static readonly Dictionary<string, string> Ok = new() { ["status"] = "OK" };

        private void Handle<TRequest>(string path, Func<TRequest, object> handler) where TRequest : class
        {
            _responseBodyCreators[path] = message =>
            {
                if (string.IsNullOrEmpty(message.Body))
                    return QuickError("Missing body");
                return JsonConvert.SerializeObject(handler(JsonConvert.DeserializeObject<TRequest>(message.Body)));
            };
        }

        #region Differences between runtimes

        protected abstract string InspectionRuntimeName { get; }
        protected abstract FindObjectsResponse FindObjects(FindObjectsRequest request);
        protected abstract bool Unpin(ulong address);
        protected virtual ReadMembersResponse ReadMembers(ReadMembersRequest request) => throw NotForThisRuntime();
        protected virtual ReadItemsResponse ReadItems(ReadItemsRequest request) => throw NotForThisRuntime();
        /// <summary>Describes a value without running target code</summary>
        protected abstract ObjectOrRemoteAddress Describe(object value);
        /// <summary>Reads a path like "this.Name" during a call</summary>
        protected abstract object ReadPath(string path, object instance, object[] args);
        /// <summary>Turns a value from the client into one the hooked method can return</summary>
        protected abstract object ToResult(ObserveTarget method, ObjectOrRemoteAddress value);
        /// <returns>Its address. 0 for no instance</returns>
        protected abstract ulong PinForHook(ObjectOrRemoteAddress instance);
        /// <returns>Why this method shouldn't be hooked, or null</returns>
        protected virtual string RiskOfHooking(ObserveTarget method) => null;
        /// <returns>False when a hook only sees the start of this method (managed constructors)</returns>
        protected virtual bool CanHookReturn(ObserveTarget method) => true;

        private NotSupportedException NotForThisRuntime() => new($"Not supported on {InspectionRuntimeName} targets");

        #endregion

        protected static T RunForClient<T>(Func<T> action)
        {
            bool previous = _calledByClient;
            _calledByClient = true;
            try
            {
                return action();
            }
            finally
            {
                _calledByClient = previous;
            }
        }

        #region Observers

        private ObserveResponse Observe(ObserveRequest request)
        {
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
                    Method = $"{method.TypeFullName}.{method.MethodName}|{method.DecoratedName}|{string.Join(",", method.ParametersTypeFullNames ?? new List<string>())}",
                    Capture = request.Capture?.ToList() ?? new List<string>(),
                    StackTraces = request.StackTraces
                };
                try
                {
                    List<Hook> hooks = new();
                    _hooks[observer.Token] = hooks;
                    _observers[observer.Token] = observer;
                    if (CanHookReturn(method))
                    {
                        // The return is hooked first: a call that starts in between is then only missed, rather than
                        // left open forever.
                        hooks.Add(Install(method, "Postfix",
                            (object self, object[] args, ref object result) => CallReturned(observer, result)));
                        hooks.Add(Install(method, "Prefix",
                            (object self, object[] args, ref object result) => CallStarted(observer, self, args, true)));
                    }
                    else
                    {
                        hooks.Add(Install(method, "Prefix",
                            (object self, object[] args, ref object result) => CallStarted(observer, self, args, false)));
                    }
                    response.Results.Add(new ObserveResult { Token = observer.Token });
                }
                catch (Exception ex)
                {
                    RemoveHooks(new[] { observer.Token });
                    response.Results.Add(new ObserveResult { Error = ex.GetBaseException().Message });
                }
            }
            return response;
        }

        private Hook Install(ObserveTarget method, string position, HarmonyWrapper.HookCallback callback)
        {
            FunctionHookRequest request = method.ToHookRequest(position, PinForHook(method.Instance));
            Hook hook = new() { Id = GenerateHookId(request), Token = AssignCallbackToken(), Instance = request.InstanceAddress };
            try
            {
                _hookingCenter.RegisterHookAndInstall(hook.Id, request.InstanceAddress, callback, hook.Token,
                    unified => HookFunction(request, unified), ResolveInstanceAddress);
            }
            catch
            {
                _hookingCenter.UnregisterHookAndUninstall(hook.Id, hook.Token);
                Unpin(hook.Instance);
                throw;
            }
            return hook;
        }

        private object Unhook(TokensRequest request)
        {
            RemoveHooks(request.Tokens);
            return Ok;
        }

        private void RemoveHooks(IEnumerable<int> tokens)
        {
            foreach (int token in tokens)
            {
                if (!_hooks.TryRemove(token, out List<Hook> hooks))
                    continue;
                foreach (Hook hook in hooks)
                {
                    try
                    {
                        _hookingCenter.UnregisterHookAndUninstall(hook.Id, hook.Token);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"[DiverBase] Failed to remove hook {hook.Id}: {ex}");
                    }
                    Unpin(hook.Instance);
                }
                if (_observers.TryRemove(token, out Observer observer))
                    DropUnread(observer);
            }
        }

        private void DropUnread(Observer observer)
        {
            List<CallRecord> unread;
            lock (observer.Calls)
            {
                observer.Removed = true;
                unread = observer.Calls.ToList();
                observer.Calls.Clear();
            }
            unread.ForEach(UnpinObjectsOf);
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
                    Sequence = Interlocked.Increment(ref _callSequence),
                    TimeUtcTicks = DateTime.UtcNow.Ticks,
                    ThreadId = GetCurrentThreadId(),
                    Depth = number - 1,
                    ByClient = _calledByClient,
                    This = Describe(self),
                    Args = args.Select(Describe).ToList(),
                    StackTrace = observer.StackTraces ? new StackTrace(2).ToString() : null
                };
                foreach (string path in observer.Capture)
                {
                    record.Captured ??= new Dictionary<string, ObjectOrRemoteAddress>();
                    try
                    {
                        record.Captured[path] = Describe(ReadPath(path, self, args));
                    }
                    catch (Exception ex)
                    {
                        record.Captured[path] = new ObjectOrRemoteAddress { Error = ex.GetBaseException().Message };
                    }
                }

                if (returnIsHooked)
                    open.Add(new OpenCall { Observer = observer, Record = record, Call = number, StartTimestamp = Stopwatch.GetTimestamp() });
                else
                    Enqueue(observer, record);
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
                    if (_openCalls[i].Call == call.Call)
                        continue;
                    Enqueue(_openCalls[i].Observer, _openCalls[i].Record);
                    _openCalls.RemoveAt(i);
                }
                _openCalls.RemoveAt(index);

                call.Record.DurationUs = (now - call.StartTimestamp) * 1_000_000.0 / Stopwatch.Frequency;
                call.Record.Returned = true;
                call.Record.Result = Describe(result);
                Enqueue(observer, call.Record);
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

        private void Enqueue(Observer observer, CallRecord record)
        {
            CallRecord dropped = null;
            lock (observer.Calls)
            {
                if (observer.Removed)
                {
                    dropped = record;
                }
                else
                {
                    if (observer.Calls.Count >= MaxQueuedCalls)
                    {
                        // The oldest calls go first
                        dropped = observer.Calls.Dequeue();
                        observer.Dropped++;
                    }
                    observer.Calls.Enqueue(record);
                }
            }
            if (dropped != null)
                UnpinObjectsOf(dropped);
        }

        /// <summary>The client never gets this record, so it can't unpin them</summary>
        private void UnpinObjectsOf(CallRecord record)
        {
            List<ObjectOrRemoteAddress> objects = new(record.Args) { record.This, record.Result };
            if (record.Captured != null)
                objects.AddRange(record.Captured.Values);
            foreach (ObjectOrRemoteAddress o in objects)
            {
                if (o is { IsPinned: true })
                    Unpin(o.RemoteAddress);
            }
        }

        private PollCallsResponse PollCalls(PollCallsRequest request)
        {
            List<Observer> observers = new();
            foreach (int token in request.Tokens)
            {
                if (_observers.TryGetValue(token, out Observer observer))
                    observers.Add(observer);
            }

            Stopwatch waited = Stopwatch.StartNew();
            while (waited.ElapsedMilliseconds < Math.Min(request.WaitMs, 5000) && observers.All(o => o.Calls.Count == 0))
                Thread.Sleep(10);

            PollCallsResponse response = new();
            while (response.Calls.Count < request.Max && TakeOldest(observers) is { } record)
                response.Calls.Add(record);
            response.Dropped = observers.Sum(o => o.Dropped);
            return response;
        }

        private static CallRecord TakeOldest(List<Observer> observers)
        {
            Observer oldest = null;
            long sequence = long.MaxValue;
            foreach (Observer observer in observers)
            {
                lock (observer.Calls)
                {
                    if (observer.Calls.Count == 0 || observer.Calls.Peek().Sequence >= sequence)
                        continue;
                    (oldest, sequence) = (observer, observer.Calls.Peek().Sequence);
                }
            }
            if (oldest == null)
                return null;
            lock (oldest.Calls)
                return oldest.Calls.Count > 0 ? oldest.Calls.Dequeue() : null;
        }

        #endregion

        #region Rules

        private ObserveResult AddRule(AddRuleRequest request)
        {
            string risk = RiskOfHooking(request.Method);
            if (risk != null)
                throw new InvalidOperationException(risk);
            bool skip = request.Action == AddRuleRequest.Skip;
            if (!skip && request.Action != AddRuleRequest.ReplaceResult)
                throw new ArgumentException($"Unknown rule action '{request.Action}'");

            object newResult = request.Result == null ? null : ToResult(request.Method, request.Result);
            List<(string Path, string Op, object Value)> conditions = request.Conditions
                .Select(c => (c.Path, c.Op, c.Value.IsNull ? null : PrimitivesEncoder.Decode(c.Value.EncodedObject, c.Value.Type)))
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

            Hook hook = Install(request.Method, skip ? "Prefix" : "Postfix", callback);
            int token = AssignCallbackToken();
            _hooks[token] = new List<Hook> { hook };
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

        protected static ObjectOrRemoteAddress DescribePrimitive(object value)
        {
            const int longest = 4000;
            if (value is not string { Length: > longest } text)
                return ObjectOrRemoteAddress.FromObj(value);
            ObjectOrRemoteAddress start = ObjectOrRemoteAddress.FromObj(text.Substring(0, longest));
            start.FullLength = text.Length;
            return start;
        }
    }
}
