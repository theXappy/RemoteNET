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
}
