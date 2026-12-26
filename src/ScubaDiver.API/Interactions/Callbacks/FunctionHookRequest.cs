using System.Collections.Generic;
using System.Diagnostics.Contracts;

namespace ScubaDiver.API.Interactions.Callbacks
{
    public class FunctionHookRequest
    {
        public string IP { get; set; }
        public int Port { get; set; }
        public string MethodName { get; set; }
        public string TypeFullName { get; set; }
        /// <summary>
        /// Optional, native targets only: the mangled name. Picks the exact function, whatever its parameters.
        /// </summary>
        public string DecoratedName { get; set; }
        public List<string> ParametersTypeFullNames { get; set; }

        public string HookPosition { get; set; } // FFS: "Pre" or "Post"

        /// <summary>
        /// Optional: If specified, only hooks on this specific instance (address). 0 means hook all instances.
        /// </summary>
        public ulong InstanceAddress { get; set; }

    }

}