using System.Collections.Generic;

namespace ScubaDiver.API.Interactions
{

    public class InvocationRequest : SessionRequest
    {
        public ulong ObjAddress { get; set; }
        /// <summary>
        /// Instead of an address and type: an object or a type. The arguments are then converted to what the method
        /// takes, and a returned object is held for the session instead of pinned
        /// </summary>
        public ObjectOrRemoteAddress Target { get; set; }
        /// <summary>Optional. Full names, to choose between overloads</summary>
        public List<string> ParameterTypes { get; set; }
        /// <summary>Run on the UI thread of the target (WPF and WinForms)</summary>
        public bool OnUiThread { get; set; }
        public string MethodName { get; set; }
        public string TypeFullName { get; set; }
        public string[] GenericArgsTypeFullNames { get; set; }
        public List<ObjectOrRemoteAddress> Parameters { get; set; }

        public InvocationRequest()
        {
            GenericArgsTypeFullNames = new string[0];
            Parameters = new();
        }
    }

}