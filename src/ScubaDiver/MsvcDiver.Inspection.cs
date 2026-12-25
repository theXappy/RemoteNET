using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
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
        private readonly object _holdsLock = new();
        /// <summary>For each session: the objects it holds, and how many times</summary>
        private readonly Dictionary<string, Dictionary<ulong, int>> _holds = new();
        /// <summary>Objects that were pinned by a hold, so they are unpinned with the last one</summary>
        private readonly HashSet<ulong> _pinnedByHolds = new();

        protected override string InspectionRuntimeName => "native";

        #region Finding and holding objects

        protected override FindObjectsResponse FindObjects(FindObjectsRequest request)
        {
            FindObjectsResponse response = new();
            HashSet<ulong> seen = new();
            foreach (HeapDump.HeapObject candidate in ScanHeap(request.TypeFilter).Objects)
            {
                if (!seen.Add(candidate.Address))
                    continue;
                response.Total++;
                response.CountsByType.TryGetValue(candidate.Type, out int count);
                response.CountsByType[candidate.Type] = count + 1;
                if (response.Items.Count < request.Limit)
                    response.Items.Add(new ValueInfo { Kind = ValueInfo.Object, Type = candidate.Type, Address = candidate.Address });
            }
            if (request.Hold)
                Hold(new ObjectsRequest { Session = request.Session, Objects = response.Items });
            return response;
        }

        protected override object Hold(ObjectsRequest request)
        {
            foreach (ValueInfo info in request.Objects)
            {
                if (info.Address == 0)
                    throw new NullReferenceException("The address is null");
                if (!_freezer.IsFrozen(info.Address))
                {
                    MsvcType type = FindType(info.Type);
                    if (_offensiveGcInitError != null)
                        throw new InvalidOperationException("Objects can't be protected from deletion in this target", _offensiveGcInitError);
                    _freezer.Pin(info.Address, type.TypeInfo);
                    lock (_holdsLock)
                        _pinnedByHolds.Add(info.Address);
                }
                lock (_holdsLock)
                {
                    if (!_holds.TryGetValue(request.Session, out var held))
                        _holds[request.Session] = held = new Dictionary<ulong, int>();
                    held.TryGetValue(info.Address, out int count);
                    held[info.Address] = count + 1;
                }
            }
            return request.Objects;
        }

        private MsvcType FindType(string fullTypeName)
        {
            ParseFullTypeName(fullTypeName, out string module, out string type);
            return _typesManager.GetType(Filter.CreatePredicate(module), Filter.CreatePredicate(type))?.Upgrade()
                   ?? throw new TypeLoadException($"There is no single type that matches '{fullTypeName}'");
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ValueInfo info in request.Objects)
                ReleaseOne(request.Session, info.Address, all: false);
        }

        protected override void ReleaseAll(string session)
        {
            List<ulong> addresses;
            lock (_holdsLock)
                addresses = _holds.TryGetValue(session, out var held) ? held.Keys.ToList() : new List<ulong>();
            foreach (ulong address in addresses)
                ReleaseOne(session, address, all: true);
            lock (_holdsLock)
                _holds.Remove(session);
        }

        private void ReleaseOne(string session, ulong address, bool all)
        {
            lock (_holdsLock)
            {
                if (!_holds.TryGetValue(session, out var held) || !held.TryGetValue(address, out int count))
                    return;
                if (!all && count > 1)
                {
                    held[address] = count - 1;
                    return;
                }
                held.Remove(address);
                if (_holds.Values.Any(other => other.ContainsKey(address)) || !_pinnedByHolds.Remove(address))
                    return;
            }
            _freezer.Unpin(address);
        }

        protected override object PinObjects(ObjectsRequest request) => Hold(request);

        #endregion

        protected override ValueInfo Describe(object value) => value switch
        {
            null => new ValueInfo { Kind = ValueInfo.Null },
            NativeObject { Address: 0 } => new ValueInfo { Kind = ValueInfo.Null },
            NativeObject native => new ValueInfo { Kind = ValueInfo.Object, Type = native.TypeInfo.FullTypeName, Address = native.Address },
            CharStar text => new ValueInfo { Kind = ValueInfo.Primitive, Type = typeof(UIntPtr).FullName, NativeType = "char*", Encoded = text.Address.ToString() },
            _ => DescribePrimitive(value)
        };

        /// <summary>
        /// Such functions get a hidden argument: where to put the result. "?A" followed by V, U or T (class, struct,
        /// union) in the place of the return type is how MSVC mangles them. Pointers and references look different.
        /// </summary>
        private static bool ReturnsClassByValue(string mangledName) =>
            mangledName != null && System.Text.RegularExpressions.Regex.IsMatch(mangledName, @"@@[A-Z]{2,4}\?[A-D][VUT]");
    }
}
