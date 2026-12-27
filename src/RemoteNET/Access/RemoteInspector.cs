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
