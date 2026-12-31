using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Diagnostics.Runtime;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;

namespace ScubaDiver
{
    /// <summary>Inspection commands for .NET targets</summary>
    public partial class DotNetDiver
    {
        protected override string InspectionRuntimeName => "managed";

        protected override bool Unpin(ulong address) => _freezer.Unpin(address);

        protected override void UnpinAll() => _freezer.UnpinAll();
    }
}
