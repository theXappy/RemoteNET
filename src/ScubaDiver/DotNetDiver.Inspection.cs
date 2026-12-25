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
            Dictionary<ulong, bool> matchByType = new();
            List<object> found = new();
            foreach (ClrObject candidate in _runtime.Heap.EnumerateObjects())
            {
                ClrType type = candidate.Type;
                if (candidate.IsFree || type?.Name == null)
                    continue;
                if (!matchByType.TryGetValue(type.MethodTable, out bool isMatch))
                {
                    isMatch = matches(type.Name);
                    for (ClrType parent = type.BaseType; request.IncludeDerived && !isMatch && parent != null; parent = parent.BaseType)
                        isMatch = parent.Name != null && matches(parent.Name);
                    matchByType[type.MethodTable] = isMatch;
                }
                if (!isMatch)
                    continue;

                response.Total++;
                response.CountsByType.TryGetValue(type.Name, out int count);
                response.CountsByType[type.Name] = count + 1;
                if (found.Count < request.Limit)
                    found.Add(_converter.ConvertFromIntPtr(candidate.Address, type.MethodTable));
            }

            foreach (object o in found)
            {
                if (request.Hold)
                    _handles.Hold(request.Session, o);
                response.Items.Add(Describe(o));
            }
            return response;
        }

        /// <summary>Reflection writes "List`1[[...]]" where ClrMD writes "List&lt;...&gt;"</summary>
        private static string ToClrMdName(string filter)
        {
            int tick = filter?.IndexOf('`') ?? -1;
            return tick < 0 ? filter : filter.Substring(0, tick) + "<*>";
        }

        protected override object Hold(ObjectsRequest request)
        {
            List<ValueInfo> results = new();
            foreach (ValueInfo info in request.Objects)
            {
                object o = ToObject(info, null);
                _handles.Hold(request.Session, o);
                results.Add(Describe(o));
            }
            return results;
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ValueInfo info in request.Objects)
                _handles.Release(request.Session, info.Handle);
        }

        protected override void ReleaseAll(string session) => _handles.ReleaseAll(session);

        /// <summary>Fixes objects in place, so their memory can be looked at. They stay pinned until /unpin</summary>
        protected override object PinObjects(ObjectsRequest request)
        {
            List<ValueInfo> results = new();
            foreach (ValueInfo info in request.Objects)
            {
                object o = ToObject(info, null);
                ValueInfo pinned = Describe(o);
                pinned.Address = _freezer.Pin(o);
                results.Add(pinned);
            }
            return results;
        }

        #endregion

        #region Values

        protected override ValueInfo Describe(object value)
        {
            if (value == null)
                return new ValueInfo { Kind = ValueInfo.Null };
            Type type = value.GetType();
            if (type.IsPrimitiveEtc())
                return DescribePrimitive(value);
            if (type.IsEnum)
                return new ValueInfo { Kind = ValueInfo.Primitive, Type = type.FullName, Assembly = type.Assembly.GetName().Name, Encoded = value.ToString() };
            if (type == typeof(HarmonyWrapper.DummyParameterReplacement))
                return new ValueInfo { Kind = "unreadable", Type = "ref struct" };

            ValueInfo info = new()
            {
                Kind = ValueInfo.Object,
                Type = type.FullName,
                Assembly = type.Assembly.GetName().Name,
                Handle = _handles.HandleOf(value)
            };
            // Only types of the runtime itself, whose code is known to be safe to call
            if (value is Array array)
                info.Count = array.Length;
            else if (value is ICollection collection && type.Namespace?.StartsWith("System.Collections") == true)
                info.Count = collection.Count;
            else if (value is Guid || value is TimeSpan || value is DateTimeOffset || value is Version)
                info.Encoded = value.ToString();
            else if (value is StringBuilder builder)
                info.Encoded = builder.ToString(0, Math.Min(builder.Length, 1000));
            return info;
        }

        /// <param name="wanted">The type the value will be used as. Null if it doesn't matter</param>
        private object ToObject(ValueInfo info, Type wanted)
        {
            if (info == null || info.Kind == ValueInfo.Null)
            {
                if (wanted is { IsValueType: true } && Nullable.GetUnderlyingType(wanted) == null)
                    throw new InvalidCastException($"null can't be used as {wanted.FullName}");
                return null;
            }

            object value;
            switch (info.Kind)
            {
                case ValueInfo.Object when info.Handle != 0:
                    value = _handles.Get(info.Handle);
                    break;
                case ValueInfo.Object:
                    if (!_freezer.TryGetPinnedObject(info.Address, out value))
                        throw new InvalidOperationException($"No pinned object at 0x{info.Address:X}");
                    break;
                case ValueInfo.TypeRef:
                    value = Resolve(info);
                    break;
                default:
                    throw new ArgumentException($"A value of kind '{info.Kind}' can't be sent");
            }

            if (wanted != null && !wanted.IsInstanceOfType(value))
                throw new InvalidCastException($"{value.GetType().FullName} can't be used as {wanted.FullName}");
            return value;
        }

        private Type Resolve(ValueInfo info)
        {
            lock (_clrMdLock)
                return _unifiedAppDomain.ResolveType(info.Type, info.Assembly);
        }

        #endregion
    }
}
