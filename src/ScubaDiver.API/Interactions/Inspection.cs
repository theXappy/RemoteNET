using System.Collections.Generic;
using ScubaDiver.API.Interactions.Callbacks;

namespace ScubaDiver.API.Interactions
{
    /// <summary>
    /// A value inside the target, or a value sent to it.
    /// Managed objects are identified by <see cref="Handle"/>, which stays valid when the garbage collector moves
    /// the object. Native objects are identified by <see cref="Address"/>.
    /// </summary>
    public class ValueInfo
    {
        public const string Null = "null";
        public const string Primitive = "value";
        public const string Object = "object";
        public const string Void = "void";
        public const string TypeRef = "type";

        public string Kind { get; set; }
        /// <summary>Full type name</summary>
        public string Type { get; set; }
        public string Assembly { get; set; }
        /// <summary>For <see cref="Primitive"/>: the value, as written by PrimitivesEncoder</summary>
        public string Encoded { get; set; }
        public ulong Address { get; set; }
        /// <summary>Native targets: the C++ type, when it says more than <see cref="Type"/> (like "int" for a raw register)</summary>
        public string NativeType { get; set; }
        public long Handle { get; set; }
        /// <summary>Number of items, for arrays and collections</summary>
        public int? Count { get; set; }
        /// <summary>Set when a long string was cut. Holds the full length.</summary>
        public int? FullLength { get; set; }
    }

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
        /// <summary>Most objects to return. 0 returns only the counts</summary>
        public int Limit { get; set; }
        /// <summary>Keep the returned objects alive until released</summary>
        public bool Hold { get; set; }
    }

    public class FindObjectsResponse
    {
        public int Total { get; set; }
        public Dictionary<string, int> CountsByType { get; set; } = new();
        public List<ValueInfo> Items { get; set; } = new();
    }

    public class ObjectsRequest : SessionRequest
    {
        public List<ValueInfo> Objects { get; set; } = new();
    }

    public class ReadMembersRequest : SessionRequest
    {
        /// <summary>Objects to read from. A <see cref="ValueInfo.TypeRef"/> reads static members</summary>
        public List<ValueInfo> Targets { get; set; } = new();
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
        public ValueInfo Value { get; set; }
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

    public class WriteMemberRequest : SessionRequest
    {
        public ValueInfo Target { get; set; }
        public string Member { get; set; }
        public ValueInfo Value { get; set; }
    }

    public class ReadItemsRequest : SessionRequest
    {
        public ValueInfo Target { get; set; }
        public int Offset { get; set; }
        public int Count { get; set; }
        public bool Hold { get; set; }
    }

    public class ReadItemsResponse
    {
        /// <summary>Null when the collection doesn't know its size</summary>
        public int? Total { get; set; }
        public bool HasMore { get; set; }
        public List<ValueInfo> Items { get; set; } = new();
    }

    public class CallRequest : SessionRequest
    {
        /// <summary>The object, or a <see cref="ValueInfo.TypeRef"/> for a static method</summary>
        public ValueInfo Target { get; set; }
        public string Method { get; set; }
        /// <summary>Optional. Full parameter type names, to choose between overloads</summary>
        public List<string> ParameterTypes { get; set; }
        public List<ValueInfo> Args { get; set; } = new();
        /// <summary>Run on the UI thread of the target (WPF and WinForms)</summary>
        public bool OnUiThread { get; set; }
    }

    /// <summary>A method to hook</summary>
    public class ObserveTarget
    {
        public string TypeFullName { get; set; }
        public string MethodName { get; set; }
        /// <summary>Native targets only: exact mangled name</summary>
        public string DecoratedName { get; set; }
        public List<string> ParametersTypeFullNames { get; set; } = new();
        public ValueInfo Instance { get; set; }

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
        public ValueInfo This { get; set; }
        public List<ValueInfo> Args { get; set; }
        public ValueInfo Result { get; set; }
        public Dictionary<string, ValueInfo> Captured { get; set; }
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
        public ValueInfo Value { get; set; }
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
        public ValueInfo Result { get; set; }
    }
}
