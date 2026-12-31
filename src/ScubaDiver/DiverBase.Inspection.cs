using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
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
        }

        private static readonly Dictionary<string, string> Ok = new() { ["status"] = "OK" };

        #region Differences between runtimes

        protected abstract string InspectionRuntimeName { get; }
        protected abstract void ReleaseAllObjects();

        #endregion

        /// <summary>The client is done, or a new one starts and the previous one may have crashed</summary>
        private void ReleaseAll()
        {
            ReleaseAllObjects();
        }
    }
}
