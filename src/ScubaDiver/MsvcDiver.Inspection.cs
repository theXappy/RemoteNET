using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Dumps;
using ScubaDiver.API.Utils;
using ScubaDiver.Rtti;

namespace ScubaDiver
{
    /// <summary>Inspection commands for native (MSVC) targets</summary>
    public partial class MsvcDiver
    {
        protected override string InspectionRuntimeName => "native";

        protected override bool Unpin(ulong address) => _freezer.Unpin(address);

        protected override void UnpinAll() => _freezer.UnpinAll();

        /// <summary>
        /// Such functions get a hidden argument: where to put the result. "?A" followed by V, U or T (class, struct,
        /// union) in the place of the return type is how MSVC mangles them. Pointers and references look different.
        /// </summary>
        private static bool ReturnsClassByValue(string mangledName) =>
            mangledName != null && Regex.IsMatch(mangledName, @"@@[A-Z]{2,4}\?[A-D][VUT]");
    }
}
