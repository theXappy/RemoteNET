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
    /// What the diver keeps for its client
    /// </summary>
    public abstract partial class DiverBase
    {
        public const int ProtocolVersion = 2;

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
            _responseBodyCreators["/release_all"] = _ =>
            {
                ReleaseAll();
                return JsonConvert.SerializeObject(Ok);
            };
            Handle<FindObjectsRequest>("/find_objects", FindObjects);
            Handle<UnpinRequest>("/unpin_many", req =>
            {
                foreach (ulong address in req.Addresses)
                    Unpin(address);
                return Ok;
            });
            Handle<ReadMembersRequest>("/read_members", ReadMembers);
            Handle<ReadItemsRequest>("/read_items", ReadItems);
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
        protected virtual FindObjectsResponse FindObjects(FindObjectsRequest request) => throw NotForThisRuntime();
        protected abstract bool Unpin(ulong address);
        protected abstract void UnpinAll();
        protected virtual ReadMembersResponse ReadMembers(ReadMembersRequest request) => throw NotForThisRuntime();
        protected virtual ReadItemsResponse ReadItems(ReadItemsRequest request) => throw NotForThisRuntime();

        private NotSupportedException NotForThisRuntime() => new($"Not supported on {InspectionRuntimeName} targets");

        #endregion

        /// <summary>The client is done, or a new one starts and the previous one may have crashed</summary>
        private void ReleaseAll()
        {
            UnpinAll();
        }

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
