using System;
using System.Collections.Generic;
using System.Linq;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Dumps;
using ScubaDiver.API.Utils;

namespace RemoteNET.Access
{
    /// <summary>
    /// Looks at one side (.NET or native) of a target, without proxies: requests in, plain data out.
    /// Works on many objects per request, so big lists stay fast. All methods can be used from any thread.
    /// </summary>
    public sealed class RemoteInspector : IDisposable
    {
        private readonly string _session;

        public DiverCommunicator Communicator { get; }
        public HelloResponse Hello { get; }
        /// <summary>Compare with <see cref="CallRecord.CausedBy"/> to recognize calls this session made itself</summary>
        public string SessionId => _session;

        internal RemoteInspector(DiverCommunicator communicator, string session)
        {
            Communicator = communicator;
            _session = session;
            Hello = communicator.Request<HelloResponse>("hello");
        }

        private T Send<T>(string path, SessionRequest request) where T : class
        {
            request.Session = _session;
            return Communicator.Request<T>(path, request);
        }

        internal void Ping() => Send<object>("session_ping", new SessionRequest());

        public IReadOnlyList<TypesDump.TypeIdentifiers> FindTypes(string filter) => Communicator.DumpTypes(filter).Types;
        public TypeDump GetType(string fullName, string assembly = null) => Communicator.DumpType(fullName, assembly);

        public FindObjectsResponse FindObjects(string typeFilter, int limit = 1000, bool includeDerived = false, bool hold = false) =>
            Send<FindObjectsResponse>("find_objects", new FindObjectsRequest
            {
                TypeFilter = typeFilter, Limit = limit, IncludeDerived = includeDerived, Hold = hold
            });

        /// <summary>Keeps objects alive in the target until <see cref="Release"/> or the end of the session</summary>
        public List<ValueInfo> Hold(params ValueInfo[] objects) =>
            Send<List<ValueInfo>>("hold", new ObjectsRequest { Objects = objects.ToList() });

        public void Release(params ValueInfo[] objects) =>
            Send<object>("release", new ObjectsRequest { Objects = objects.ToList() });

        /// <summary>Fixes objects in memory and returns them with their address</summary>
        public List<ValueInfo> Pin(params ValueInfo[] objects) =>
            Send<List<ValueInfo>>("pin_objects", new ObjectsRequest { Objects = objects.ToList() });

        public ReadMembersResponse ReadMembers(IEnumerable<ValueInfo> targets, IEnumerable<string> members = null, bool runGetters = false) =>
            Send<ReadMembersResponse>("read_members", new ReadMembersRequest
            {
                Targets = targets.ToList(), Members = members?.ToList(), RunGetters = runGetters
            });

        public MemberValue WriteMember(ValueInfo target, string member, ValueInfo value) =>
            Send<MemberValue>("write_member", new WriteMemberRequest { Target = target, Member = member, Value = value });

        public ReadItemsResponse ReadItems(ValueInfo target, int offset = 0, int count = 100, bool hold = false) =>
            Send<ReadItemsResponse>("read_items", new ReadItemsRequest { Target = target, Offset = offset, Count = count, Hold = hold });

        public ValueInfo Call(ValueInfo target, string method, IEnumerable<ValueInfo> args = null,
            IEnumerable<string> parameterTypes = null, bool onUiThread = false) =>
            Send<ValueInfo>("call", new CallRequest
            {
                Target = target,
                Method = method,
                Args = args?.ToList() ?? new List<ValueInfo>(),
                ParameterTypes = parameterTypes?.ToList(),
                OnUiThread = onUiThread
            });

        public ObserveResponse Observe(ObserveRequest request) => Send<ObserveResponse>("observe", request);
        public ObserveResult AddRule(AddRuleRequest request) => Send<ObserveResult>("add_rule", request);
        /// <summary>Removes observers and rules. No tokens means all of this session's</summary>
        public void Unhook(params int[] tokens) => Send<object>("unhook", new TokensRequest { Tokens = tokens.ToList() });
        public PollCallsResponse PollCalls(int max = 1000, int waitMs = 0) =>
            Send<PollCallsResponse>("poll_calls", new PollCallsRequest { Max = max, WaitMs = waitMs });

        public static ValueInfo ToValue(object value) => value switch
        {
            null => new ValueInfo { Kind = ValueInfo.Null },
            ValueInfo info => info,
            _ => new ValueInfo { Kind = ValueInfo.Primitive, Type = value.GetType().FullName, Encoded = PrimitivesEncoder.Encode(value) }
        };

        public static ValueInfo ToType(string fullName, string assembly = null) =>
            new() { Kind = ValueInfo.TypeRef, Type = fullName, Assembly = assembly };

        /// <returns>The value itself for simple values, null for null, or the <see cref="ValueInfo"/> of an object</returns>
        public static object FromValue(ValueInfo info)
        {
            if (info == null || info.Kind is ValueInfo.Null or ValueInfo.Void)
                return null;
            if (info.Kind != ValueInfo.Primitive)
                return info;
            Type type = typeof(object).Assembly.GetType(info.Type);
            // An enum of the target: its name
            return type == null ? info.Encoded : PrimitivesEncoder.Decode(info.Encoded, type);
        }

        public void Dispose()
        {
            try
            {
                Send<object>("session_end", new SessionRequest());
            }
            catch
            {
                // The target may be gone
            }
            Communicator.Dispose();
        }
    }
}
