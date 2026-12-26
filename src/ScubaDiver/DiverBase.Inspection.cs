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
    /// Client sessions
    /// </summary>
    public abstract partial class DiverBase
    {
        public const int ProtocolVersion = 2;
        private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(60);
        /// <summary>The session whose request runs target code on this thread, if any</summary>
        [ThreadStatic] protected static string CurrentCaller;

        protected sealed class ClientSession
        {
            public string Id;
            public long LastSeen = Stopwatch.GetTimestamp();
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
