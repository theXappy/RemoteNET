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
                if (response.Items.Count < request.Limit)
                    response.Items.Add(ObjectOrRemoteAddress.FromToken(candidate.Address, candidate.Type));
            }
            foreach (ObjectOrRemoteAddress found in response.Items)
                Hold(request.Session, found);
            return response;
        }

        private void Hold(string session, ObjectOrRemoteAddress o)
        {
            if (!_freezer.IsFrozen(o.RemoteAddress))
            {
                MsvcType type = FindType(o.Type);
                if (_offensiveGcInitError != null)
                    throw new InvalidOperationException("Objects can't be protected from deletion in this target", _offensiveGcInitError);
                _freezer.Pin(o.RemoteAddress, type.TypeInfo);
                lock (_holdsLock)
                    _pinnedByHolds.Add(o.RemoteAddress);
            }
            lock (_holdsLock)
            {
                if (!_holds.TryGetValue(session, out var held))
                    _holds[session] = held = new Dictionary<ulong, int>();
                held.TryGetValue(o.RemoteAddress, out int count);
                held[o.RemoteAddress] = count + 1;
            }
            o.IsHeld = true;
        }

        /// <summary>Someone got this object by its address, and expects it to stay pinned after the holds end</summary>
        private void KeepPinned(ulong address)
        {
            lock (_holdsLock)
                _pinnedByHolds.Remove(address);
        }

        private MsvcType FindType(string fullTypeName)
        {
            ParseFullTypeName(fullTypeName, out string module, out string type);
            return _typesManager.GetType(Filter.CreatePredicate(module), Filter.CreatePredicate(type))?.Upgrade()
                   ?? throw new TypeLoadException($"There is no single type that matches '{fullTypeName}'");
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ObjectOrRemoteAddress info in request.Objects)
                ReleaseOne(request.Session, info.RemoteAddress, all: false);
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

        #endregion

        protected override ObjectOrRemoteAddress Describe(object value) => value switch
        {
            null => ObjectOrRemoteAddress.Null,
            NativeObject native => ObjectOrRemoteAddress.FromToken(native.Address, native.TypeInfo.FullTypeName),
            _ => DescribePrimitive(value)
        };

        private InvocationResults Call(InvocationRequest request)
        {
            if (request.OnUiThread)
                throw new NotSupportedException("Running on the UI thread is only supported on .NET targets");
            ObjectOrRemoteAddress target = request.Target;
            if (target.IsNull)
                throw new NullReferenceException("The target object is null");
            (string owner, int offset) = target.IsType ? (target.Type, 0) : FindOwner(target.Type, request.MethodName);
            request.ObjAddress = target.IsType ? 0 : target.RemoteAddress + (ulong)offset;
            request.TypeFullName = owner;
            request.Parameters = request.Parameters.Select(ToNativeArgument).ToList();

            string json = InvokeNative(request, out string returnType);
            if (json.StartsWith("{\"error\":", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(JsonConvert.DeserializeObject<DiverError>(json).Error);
            if (returnType == "void")
                return new InvocationResults { VoidReturnType = true };
            InvocationResults results = JsonConvert.DeserializeObject<InvocationResults>(json);
            ObjectOrRemoteAddress result = results.ReturnedObjectOrAddress;
            result.NativeType = returnType;
            if (result is { IsRemoteAddress: true, IsNull: false })
                Hold(request.Session, result);
            return results;
        }

        /// <summary>A non-virtual method belongs to the base class that declares it: find that class</summary>
        /// <returns>Its name, and where its part of the object starts</returns>
        private (string Type, int Offset) FindOwner(string fullTypeName, string methodName)
        {
            MsvcType type = FindType(fullTypeName);
            bool Has(MsvcType t) => t.GetMethods().Any(m => m.Name == methodName || m.UndecoratedFunc.DecoratedName == methodName);
            if (Has(type))
                return (fullTypeName, 0);
            ParseFullTypeName(fullTypeName, out string module, out _);
            foreach (RttiBaseClasses.BaseClass baseClass in RttiBaseClasses.Of(type.TypeInfo))
            {
                MsvcType baseType = _typesManager.GetType(Filter.CreatePredicate(module), Filter.CreatePredicate(baseClass.Name))?.Upgrade();
                if (baseType != null && Has(baseType))
                    return ($"{module}!{baseClass.Name}", baseClass.Offset);
            }
            return (fullTypeName, 0);
        }

        private static ObjectOrRemoteAddress ToNativeArgument(ObjectOrRemoteAddress info)
        {
            if (info.IsNull)
                return ObjectOrRemoteAddress.FromObj((ulong)0);
            if (info.IsType)
                throw new ArgumentException("A type can't be sent to a native function");
            if (info.IsRemoteAddress || info.Type != typeof(string).FullName)
                return info;
            // The function may keep the pointer, so this small copy is never freed
            string text = (string)PrimitivesEncoder.Decode(info.EncodedObject, typeof(string));
            bool wide = info.NativeType?.Contains("wchar_t") == true;
            IntPtr copy = wide ? Marshal.StringToHGlobalUni(text) : Marshal.StringToCoTaskMemUTF8(text);
            return ObjectOrRemoteAddress.FromObj((ulong)copy);
        }

        #region Hooks

        protected override object ReadPath(string path, object instance, object[] args)
        {
            if (path == "this")
                return (instance as NativeObject)?.Address ?? 0;
            if (path.StartsWith("arg") && int.TryParse(path.Substring(3), out int index) && index < args.Length)
            {
                return args[index] switch
                {
                    NativeObject native => native.Address,
                    var other => other
                };
            }
            throw new ArgumentException($"'{path}' is not 'this' or one of the arguments. Members can't be read on native targets");
        }

        protected override object ToResult(ObserveTarget method, ObjectOrRemoteAddress value)
        {
            if (value.IsType)
                throw new ArgumentException("A type can't be returned from a native function");
            object result = value.IsRemoteAddress ? (nuint)value.RemoteAddress : PrimitivesEncoder.Decode(value.EncodedObject, value.Type);
            return result is string
                ? throw new ArgumentException("Returning text from a native function is not supported")
                : result;
        }

        protected override ulong AddressForHook(ObjectOrRemoteAddress instance) => instance?.RemoteAddress ?? 0;

        protected override string RiskOfHooking(ObserveTarget method)
        {
            if (method.DecoratedName?.EndsWith("ZZ") == true)
                return "This function takes a variable number of arguments. Hooking those can crash the target";
            if (ReturnsClassByValue(method.DecoratedName))
                return "This function returns a class by value. Its arguments can't be read correctly";
            return null;
        }

        /// <summary>
        /// Such functions get a hidden argument: where to put the result. "?A" followed by V, U or T (class, struct,
        /// union) in the place of the return type is how MSVC mangles them. Pointers and references look different.
        /// </summary>
        private static bool ReturnsClassByValue(string mangledName) =>
            mangledName != null && Regex.IsMatch(mangledName, @"@@[A-Z]{2,4}\?[A-D][VUT]");

        #endregion
    }
}
