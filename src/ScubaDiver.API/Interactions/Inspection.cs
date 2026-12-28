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
}
