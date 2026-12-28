using System.Collections.Generic;
using ScubaDiver.API.Interactions.Callbacks;

namespace ScubaDiver.API.Interactions
{
    public class HelloResponse
    {
        public int ProtocolVersion { get; set; }
        public string Runtime { get; set; }
        public string RuntimeVersion { get; set; }
        public bool Is64Bit { get; set; }
        public int ProcessId { get; set; }
        public List<string> Features { get; set; }
    }

    /// <summary>
    /// Everything a client holds in the target (objects, observers, rules) belongs to its session, and is released
    /// when the session ends or stops sending requests.
    /// </summary>
    public class SessionRequest
    {
        public string Session { get; set; }
    }

    public class FindObjectsRequest : SessionRequest
    {
        /// <summary>Full type name. '*' matches any text</summary>
        public string TypeFilter { get; set; }
        public bool IncludeDerived { get; set; }
        /// <summary>Most objects to return. 0 only counts them</summary>
        public int Limit { get; set; }
    }

    public class FindObjectsResponse
    {
        public int Total { get; set; }
        public List<ObjectOrRemoteAddress> Items { get; set; } = new();
    }

    public class ObjectsRequest : SessionRequest
    {
        public List<ObjectOrRemoteAddress> Objects { get; set; } = new();
    }

    public class ReadMembersRequest : SessionRequest
    {
        /// <summary>Objects to read from. A <see cref="ObjectOrRemoteAddress.IsType"/> reads static members</summary>
        public List<ObjectOrRemoteAddress> Targets { get; set; } = new();
        /// <summary>Members to read. Empty reads every field</summary>
        public List<string> Members { get; set; }
        /// <summary>Property getters are code in the target, so they only run when this is set</summary>
        public bool RunGetters { get; set; }
    }

    public class MemberValue
    {
        public string Name { get; set; }
        public string DeclaredType { get; set; }
        /// <summary>"field" or "property"</summary>
        public string Source { get; set; }
        public bool CanWrite { get; set; }
        public ObjectOrRemoteAddress Value { get; set; }
        public string Error { get; set; }
    }

    public class ObjectMembers
    {
        public List<MemberValue> Members { get; set; } = new();
        public string Error { get; set; }
    }

    public class ReadMembersResponse
    {
        public List<ObjectMembers> Results { get; set; } = new();
    }

    public class ReadItemsRequest : SessionRequest
    {
        public ObjectOrRemoteAddress Target { get; set; }
        public int Offset { get; set; }
        public int Count { get; set; }
    }

    public class ReadItemsResponse
    {
        /// <summary>Null when the collection doesn't know its size</summary>
        public int? Total { get; set; }
        public bool HasMore { get; set; }
        public List<ObjectOrRemoteAddress> Items { get; set; } = new();
    }

    /// <summary>A method to hook</summary>
    public class ObserveTarget
    {
        public string TypeFullName { get; set; }
        public string MethodName { get; set; }
        /// <summary>Native targets only: exact mangled name</summary>
        public string DecoratedName { get; set; }
        public List<string> ParametersTypeFullNames { get; set; } = new();
        public ObjectOrRemoteAddress Instance { get; set; }

        public FunctionHookRequest ToHookRequest(string position, ulong instanceAddress) => new()
        {
            TypeFullName = TypeFullName,
            MethodName = MethodName,
            DecoratedName = DecoratedName,
            ParametersTypeFullNames = ParametersTypeFullNames,
            HookPosition = position,
            InstanceAddress = instanceAddress,
        };
    }

    public class ObserveRequest : SessionRequest
    {
        public List<ObserveTarget> Methods { get; set; } = new();
        /// <summary>Extra values to read during the call, like "this.Name" or "arg0.Total" (managed targets)</summary>
        public List<string> Capture { get; set; }
        public bool StackTraces { get; set; }
        /// <summary>Allow hooking functions that are known to be risky (variadic ones)</summary>
        public bool Force { get; set; }
    }

    public class ObserveResult
    {
        public int Token { get; set; }
        public string Error { get; set; }
    }

    public class ObserveResponse
    {
        /// <summary>One per requested method, in the same order</summary>
        public List<ObserveResult> Results { get; set; } = new();
    }

    public class TokensRequest : SessionRequest
    {
        /// <summary>Empty means all of the session's tokens</summary>
        public List<int> Tokens { get; set; } = new();
    }

    public class PollCallsRequest : SessionRequest
    {
        public int Max { get; set; } = 1000;
        /// <summary>How long to wait for the first call</summary>
        public int WaitMs { get; set; }
    }

    public class CallRecord
    {
        public int Token { get; set; }
        public long Sequence { get; set; }
        public long TimeUtcTicks { get; set; }
        public int ThreadId { get; set; }
        public int Depth { get; set; }
        /// <summary>-1 when unknown</summary>
        public double DurationUs { get; set; } = -1;
        /// <summary>False when the call ended without returning (an exception), or can't be followed to its end</summary>
        public bool Returned { get; set; }
        /// <summary>The session whose request caused this call, if any</summary>
        public string CausedBy { get; set; }
        public ObjectOrRemoteAddress This { get; set; }
        public List<ObjectOrRemoteAddress> Args { get; set; }
        public ObjectOrRemoteAddress Result { get; set; }
        public Dictionary<string, ObjectOrRemoteAddress> Captured { get; set; }
        public string StackTrace { get; set; }
    }

    public class PollCallsResponse
    {
        public List<CallRecord> Calls { get; set; } = new();
        /// <summary>Calls lost since the session started, because they came faster than they were read</summary>
        public long Dropped { get; set; }
    }

    public class RuleCondition
    {
        /// <summary>"arg0", "this" or, on managed targets, a path like "this.Name"</summary>
        public string Path { get; set; }
        /// <summary>==, !=, &lt;, &lt;=, &gt;, &gt;=, contains</summary>
        public string Op { get; set; }
        public ObjectOrRemoteAddress Value { get; set; }
    }

    /// <summary>
    /// Changes calls inside the target, without a round trip to the client. All conditions must hold.
    /// </summary>
    public class AddRuleRequest : SessionRequest
    {
        public const string Skip = "skip";
        public const string ReplaceResult = "result";

        public ObserveTarget Method { get; set; }
        public List<RuleCondition> Conditions { get; set; } = new();
        public string Action { get; set; }
        /// <summary>The result to return. Not needed for methods that return nothing</summary>
        public ObjectOrRemoteAddress Result { get; set; }
    }
}
