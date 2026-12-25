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

        protected override ValueInfo Call(CallRequest request)
        {
            if (request.OnUiThread)
                throw new NotSupportedException("Running on the UI thread is only supported on .NET targets");
            bool isStatic = request.Target.Kind == ValueInfo.TypeRef;
            (string owner, int offset) = isStatic ? (request.Target.Type, 0) : FindOwner(request.Target.Type, request.Method);
            InvocationRequest invocation = new()
            {
                ObjAddress = isStatic ? 0 : request.Target.Address + (ulong)offset,
                TypeFullName = owner,
                MethodName = request.Method,
                GenericArgsTypeFullNames = Array.Empty<string>(),
                Parameters = request.Args.Select(ToNativeArgument).ToList()
            };
            if (!isStatic && request.Target.Address == 0)
                throw new NullReferenceException("The target object is null");

            string json = InvokeNative(invocation, out string returnType);
            if (json.StartsWith("{\"error\":", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(JsonConvert.DeserializeObject<DiverError>(json).Error);
            if (returnType == "void")
                return new ValueInfo { Kind = ValueInfo.Void };

            ObjectOrRemoteAddress result = JsonConvert.DeserializeObject<InvocationResults>(json).ReturnedObjectOrAddress;
            if (result.IsNull)
                return new ValueInfo { Kind = ValueInfo.Null, NativeType = returnType };
            if (result.IsRemoteAddress)
                return new ValueInfo { Kind = ValueInfo.Object, Type = result.Type, Address = result.RemoteAddress, NativeType = returnType };
            return new ValueInfo { Kind = ValueInfo.Primitive, Type = result.Type, Encoded = result.EncodedObject, NativeType = returnType };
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

        private static ObjectOrRemoteAddress ToNativeArgument(ValueInfo info)
        {
            switch (info.Kind)
            {
                case ValueInfo.Null:
                    return ObjectOrRemoteAddress.FromObj((ulong)0);
                case ValueInfo.Object:
                    return ObjectOrRemoteAddress.FromToken(info.Address, info.Type);
                case ValueInfo.Primitive when info.Type == typeof(string).FullName:
                    // The function may keep the pointer, so this small copy is never freed
                    string text = (string)PrimitivesEncoder.Decode(info.Encoded, typeof(string));
                    bool wide = info.NativeType?.Contains("wchar_t") == true;
                    IntPtr copy = wide ? Marshal.StringToHGlobalUni(text) : Marshal.StringToCoTaskMemUTF8(text);
                    return ObjectOrRemoteAddress.FromObj((ulong)copy);
                case ValueInfo.Primitive:
                    return new ObjectOrRemoteAddress { EncodedObject = info.Encoded, Type = info.Type };
                default:
                    throw new ArgumentException($"A value of kind '{info.Kind}' can't be sent");
            }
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
                    CharStar text => text.Address,
                    var other => other
                };
            }
            throw new ArgumentException($"'{path}' is not 'this' or one of the arguments. Members can't be read on native targets");
        }

        protected override object ToResult(ObserveTarget method, ValueInfo value)
        {
            object result = value.Kind switch
            {
                ValueInfo.Null => (nuint)0,
                ValueInfo.Object => (nuint)value.Address,
                ValueInfo.Primitive => PrimitivesEncoder.Decode(value.Encoded, value.Type),
                _ => throw new ArgumentException($"A value of kind '{value.Kind}' can't be returned")
            };
            return result is string
                ? throw new ArgumentException("Returning text from a native function is not supported")
                : result;
        }

        protected override ulong AddressForHook(ValueInfo instance) => instance?.Address ?? 0;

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
            mangledName != null && System.Text.RegularExpressions.Regex.IsMatch(mangledName, @"@@[A-Z]{2,4}\?[A-D][VUT]");

        #endregion
    }
}
