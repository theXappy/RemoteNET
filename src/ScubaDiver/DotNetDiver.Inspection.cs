using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Diagnostics.Runtime;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;

namespace ScubaDiver
{
    /// <summary>Inspection commands for .NET targets</summary>
    public partial class DotNetDiver
    {
        private readonly HandleTable _handles = new();

        protected override string InspectionRuntimeName => "managed";

        #region Finding and holding objects

        protected override FindObjectsResponse FindObjects(FindObjectsRequest request)
        {
            Predicate<string> matches = Filter.CreatePredicate(ToClrMdName(request.TypeFilter));
            // An object can move between the snapshot and the moment we take a reference to it. Then start over.
            const int tries = 5;
            for (int i = 1; ; i++)
            {
                RefreshRuntime();
                try
                {
                    lock (_clrMdLock)
                        return FindInSnapshot(request, matches);
                }
                catch (ArgumentException) when (i < tries)
                {
                    // Compact the heap now, so it's less likely to happen during the next try
                    GC.Collect();
                }
            }
        }

        private FindObjectsResponse FindInSnapshot(FindObjectsRequest request, Predicate<string> matches)
        {
            FindObjectsResponse response = new();
            List<object> found = new();
            foreach (ClrObject candidate in MatchingObjects(matches, request.IncludeDerived))
            {
                response.Total++;
                if (found.Count < request.Limit)
                    found.Add(_converter.ConvertFromIntPtr(candidate.Address, candidate.Type.MethodTable));
            }
            response.Items = found.Select(o => Hold(request.Session, o, DescribeObject(o))).ToList();
            return response;
        }

        /// <summary>The objects of the current snapshot whose type matches</summary>
        private IEnumerable<ClrObject> MatchingObjects(Predicate<string> matches, bool includeDerived)
        {
            Dictionary<ulong, bool> matchByType = new();
            foreach (ClrObject candidate in _runtime.Heap.EnumerateObjects())
            {
                ClrType type = candidate.Type;
                if (candidate.IsFree || type?.Name == null)
                    continue;
                if (!matchByType.TryGetValue(type.MethodTable, out bool isMatch))
                {
                    isMatch = matches(type.Name);
                    for (ClrType parent = type.BaseType; includeDerived && !isMatch && parent != null; parent = parent.BaseType)
                        isMatch = parent.Name != null && matches(parent.Name);
                    matchByType[type.MethodTable] = isMatch;
                }
                if (isMatch)
                    yield return candidate;
            }
        }

        private ObjectOrRemoteAddress Hold(string session, object o, ObjectOrRemoteAddress described)
        {
            if (described.Handle != 0)
            {
                _handles.Hold(session, o);
                described.IsHeld = true;
            }
            return described;
        }

        /// <summary>Reflection writes "List`1[[...]]" where ClrMD writes "List&lt;...&gt;"</summary>
        private static string ToClrMdName(string filter)
        {
            int tick = filter?.IndexOf('`') ?? -1;
            return tick < 0 ? filter : filter.Substring(0, tick) + "<*>";
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ObjectOrRemoteAddress info in request.Objects)
                _handles.Release(request.Session, info.Handle);
        }

        protected override void ReleaseAll(string session) => _handles.ReleaseAll(session);

        #endregion

        #region Values

        /// <summary>Describes a value as an object, even when it's a string or a boxed number</summary>
        private ObjectOrRemoteAddress DescribeObject(object value)
        {
            Type type = value.GetType();
            ObjectOrRemoteAddress info = new()
            {
                IsRemoteAddress = true,
                Type = type.FullName,
                Assembly = type.Assembly.GetName().Name,
                Handle = _handles.HandleOf(value)
            };
            // Only types of the runtime itself, whose code is known to be safe to call
            if (value is Array array)
                info.Count = array.Length;
            else if (value is ICollection collection && type.Namespace?.StartsWith("System.Collections") == true)
                info.Count = collection.Count;
            else if (value is string text)
                info.EncodedObject = text.Substring(0, Math.Min(text.Length, 1000));
            else if (value is Guid || value is TimeSpan || value is DateTimeOffset || value is Version)
                info.EncodedObject = value.ToString();
            else if (value is StringBuilder builder)
                info.EncodedObject = builder.ToString(0, Math.Min(builder.Length, 1000));
            return info;
        }

        #endregion
    }
}
