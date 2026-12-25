using ScubaDiver.API;
using ScubaDiver.API.Hooking;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Callbacks;
using ScubaDiver.API.Interactions.Dumps;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;
using ScubaDiver.Rtti;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Threading;

namespace ScubaDiver
{
    public class MsvcDiver : DiverBase
    {
        private MsvcTypesManager _typesManager = null;
        // The offensive GC keeps objects handed to clients alive: every object returned is pinned, and pinned
        // objects are never freed (`free` hooks) or destroyed (destructor hooks). It is always on.
        private readonly MsvcOffensiveGC _offensiveGC = new();
        private readonly MsvcFrozenItemsCollection _freezer;
        // Set if the `free` hooks could not be installed at start; pinning then fails instead of returning objects
        // that are not protected.
        private Exception _offensiveGcInitError;

        public MsvcDiver(IRequestsListener listener) : base(listener)
        {
            _responseBodyCreators["/gc"] = MakeGcHookModuleResponse;
            _responseBodyCreators["/gc_stats"] = MakeGcStatsResponse;
            _typesManager = new MsvcTypesManager();
            _freezer = new MsvcFrozenItemsCollection(_offensiveGC, _typesManager);
        }

        public override void Start()
        {
            Logger.Debug("[MsvcDiver] Is logging debugs in release? " + Logger.DebugInRelease.Value);

            // Load or Hijack Newtonsoft.Json
            var nsJson = InitNewtonsoftJson();
            Logger.Debug("[MsvcDiver] Newtonsoft.Json's module path: " + nsJson.Location);

            // Install the `free` hooks before serving any request, so no object is returned before they are in place.
            try
            {
                _offensiveGC.HookFreeFuncsInAllModules(_typesManager.GetUndecoratedModules());
            }
            catch (Exception e)
            {
                _offensiveGcInitError = e;
                Logger.Debug($"[MsvcDiver] Offensive GC init failed, pinning will fail: {e}");
            }

            // Drops the hooks of clients that went away without unhooking (e.g. a killed rnet-trace).
            System.Threading.Tasks.Task.Run(CallbacksEndpointsMonitor);

            base.Start();
        }



        /// <summary>
        /// Instance tracking for a module: hooks its constructors, destructors and `operator new` to record live
        /// instances and class sizes (see /gc_stats). Not needed for pinning, which is always on.
        /// </summary>
        protected string MakeGcHookModuleResponse(ScubaDiverMessage req)
        {
            string assemblyFilter = req.QueryString.Get("assembly");
            if (assemblyFilter == null || assemblyFilter == "*")
                return QuickError("'assembly' parameter can't be null or wildcard.");

            Predicate<string> moduleNameFilter = Filter.CreatePredicate(assemblyFilter);
            List<UndecoratedModule> undecoratedModules = _typesManager.GetUndecoratedModules(moduleNameFilter);
            try
            {
                _offensiveGC.HookModules(undecoratedModules);
            }
            catch (Exception e)
            {
                Logger.Debug($"[{nameof(MsvcDiver)}] {nameof(MakeGcHookModuleResponse)} Exception: " + e);
            }

            return "{\"status\":\"ok\"}";
        }
        protected string MakeGcStatsResponse(ScubaDiverMessage req)
        {
            Dictionary<string, object> output = new Dictionary<string, object>();
            output["ClassInstances"] = _offensiveGC.ClassInstances;
            output["ClassSizes"] = _offensiveGC.ClassSizes;
            output["AddressesSizes"] = _offensiveGC.AddressesSizes;
            return JsonConvert.SerializeObject(output);
        }

        private List<SafeHandle> _injectedDlls = new();
        private IEqualityComparer<string> TypesComparer = new ParameterNamesComparer();

        protected override string MakeInjectDllResponse(ScubaDiverMessage req)
        {
            string dllPath = req.QueryString.Get("dll_path");
            if (string.IsNullOrEmpty(dllPath))
            {
                return QuickError("Missing 'dll_path' parameter");
            }

            try
            {
                string dllDirectory = Path.GetDirectoryName(dllPath);
                if (!Windows.Win32.PInvoke.SetDllDirectory(dllDirectory))
                {
                    Logger.Debug($"SetDllDirectory failed for: {dllDirectory} with error code: {Marshal.GetLastWin32Error()}");
                }
                
                var handle = Windows.Win32.PInvoke.LoadLibrary(dllPath);

                if (handle.IsInvalid)
                    return "{\"status\":\"dll load failed\"}";

                // We must keep a reference or FreeLibrary will automatically be called the the handle object is destructed
                _injectedDlls.Add(handle as SafeHandle);

                // Must take a new snapshot to see our new module
                RefreshRuntime();

                return "{\"status\":\"dll loaded\"}";
            }
            catch (Exception ex)
            {
                return QuickError(ex);
            }
        }


        protected override string MakeDomainsResponse(ScubaDiverMessage req)
        {
            RefreshRuntime();

            List<DomainsDump.AvailableDomain> available = new();
            var modules = _typesManager.GetUndecoratedModules();
            var moduleNames = modules
                .Select(m => m.Name)
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .ToList();
            var dom = new DomainsDump.AvailableDomain()
            {
                Name = "dummy_domain",
                AvailableModules = moduleNames
            };
            available.Add(dom);

            DomainsDump dd = new()
            {
                Current = "dummy_domain",
                AvailableDomains = available
            };

            return JsonConvert.SerializeObject(dd);
        }


        protected override void RefreshRuntime() => RefreshRuntimeInternal(false);

        protected void RefreshRuntimeInternal(bool force)
        {
            _typesManager.RefreshIfNeeded();
        }

        protected override Action HookFunction(FunctionHookRequest request, HarmonyWrapper.HookCallback patchCallback)
        {
            var hookPosition = (HarmonyPatchPosition)Enum.Parse(typeof(HarmonyPatchPosition), request.HookPosition);
            if (!Enum.IsDefined(typeof(HarmonyPatchPosition), hookPosition))
                throw new Exception("hook_position has an invalid or unsupported value");

            string rawTypeFilter = request.TypeFullName;
            string methodName = request.MethodName;
            ParseFullTypeName(rawTypeFilter, out var rawModuleFilter, out rawTypeFilter);

            MsvcType targetType = _typesManager.GetType(rawModuleFilter, rawTypeFilter).Upgrade();
            if (targetType == null)
                throw new Exception($"Failed to find type {rawTypeFilter} in module {rawModuleFilter}");

            // Find all methods with the requested name
            IEnumerable<MsvcMethod> overloads = targetType.GetMethods().Where(method => method.Name == methodName);
            if (!string.IsNullOrEmpty(request.DecoratedName))
                overloads = targetType.GetMethods().Where(method => method.UndecoratedFunc.DecoratedName == request.DecoratedName);
            IEnumerable<UndecoratedFunction> overloadsUndecFuncs = overloads.Select(func => func.UndecoratedFunc);
            // Find the specific overload with the right argument types
            UndecoratedFunction methodToHook = overloadsUndecFuncs.SingleOrDefault(method =>
            {
                bool isStatic = false;
                if (method is UndecoratedExportedFunc exportedFunc)
                {
                    isStatic = exportedFunc.IsStatic;
                }
                var actualArgs = method.ArgTypes;
                if (!isStatic)
                {
                    // Skip "this" pointer
                    actualArgs = actualArgs.Skip(1).ToArray();
                }
                return !string.IsNullOrEmpty(request.DecoratedName) ||
                       actualArgs.SequenceEqual(request.ParametersTypeFullNames, TypesComparer);
            });

            if (methodToHook == null)
            {
                string wanted = string.Join(", ", request.ParametersTypeFullNames ?? new List<string>());
                string candidates = string.Join(" | ", overloadsUndecFuncs.Select(m =>
                {
                    bool isStatic = m is UndecoratedExportedFunc ef && ef.IsStatic;
                    var a = m.ArgTypes ?? new string[0];
                    if (!isStatic) a = a.Skip(1).ToArray();
                    return string.Join(", ", a);
                }));
                throw new Exception($"No matches for {methodName}({wanted}) in type {targetType}. Candidate overloads: [{candidates}]");
            }

            Logger.Debug("[MsvcDiver] Hook Method - Resolved Method");
            Logger.Debug($"[MsvcDiver] Hooking function {methodName}...");

            // TODO: Is "nuint" return type always right here?
            DetoursNetWrapper.Instance.AddHook(targetType.TypeInfo, methodToHook, patchCallback, hookPosition);
            Logger.Debug($"[MsvcDiver] Hooked function {methodName}!");

            Action unhook = () =>
            {
                DetoursNetWrapper.Instance.RemoveHook(methodToHook, patchCallback);
            };
            return unhook;
        }


        protected override ObjectOrRemoteAddress InvokeEventCallback(IPEndPoint callbacksEndpoint, int token, string stackTrace, object retValue, params object[] parameters)
            => throw new Exception("InvokeEventCallback is not implemented in MsvcDiver. This should never be called.");

        protected override HookResponse InvokeHookCallback(IPEndPoint callbacksEndpoint, int token, string stackTrace, object retValue, params object[] parameters)
        {
            ReverseCommunicator reverseCommunicator = new(callbacksEndpoint);

            ObjectOrRemoteAddress[] remoteParams = new ObjectOrRemoteAddress[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                object parameter = parameters[i];
                if (parameter == null)
                {
                    remoteParams[i] = ObjectOrRemoteAddress.Null;
                }
                else if (parameter.GetType().IsPrimitiveEtc())
                {
                    remoteParams[i] = ObjectOrRemoteAddress.FromObj(parameter);
                }
                else if (parameter is NativeObject nativeObj)
                {
                    // TODO: Freeze?
                    remoteParams[i] = ObjectOrRemoteAddress.FromToken(nativeObj.Address, nativeObj.TypeInfo.FullTypeName);
                }
                else if (parameter is CharStar charStar)
                {
                    // TODO: Freeze?
                    var oora = ObjectOrRemoteAddress.FromToken(charStar.Address, typeof(CharStar).FullName);
                    oora.EncodedObject = charStar.Value;
                    remoteParams[i] = oora;
                }
                else // Not primitive
                {
                    Logger.Debug($"Unexpected non native argument to hooked method. Type: {remoteParams[i].GetType().FullName}");
                    throw new Exception($"Unexpected non native argument to hooked method. Type: {remoteParams[i].GetType().FullName}");
                }
            }

            ObjectOrRemoteAddress retValueOora;
            if (retValue == null)
            {
                retValueOora = ObjectOrRemoteAddress.Null;
            }
            else if (retValue.GetType().IsPrimitiveEtc())
            {
                retValueOora = ObjectOrRemoteAddress.FromObj(retValue);
            }
            else if (retValue is NativeObject nativeObj)
            {
                // TODO: Freeze?
                retValueOora = ObjectOrRemoteAddress.FromToken(nativeObj.Address, nativeObj.TypeInfo.FullTypeName);
            }
            else if (retValue is CharStar charStar)
            {
                // TODO: Freeze?
                var oora = ObjectOrRemoteAddress.FromToken(charStar.Address, typeof(CharStar).FullName);
                oora.EncodedObject = charStar.Value;
                retValueOora = oora;
            }
            else // Not primitive
            {
                Logger.Debug($"Unexpected non native ret value of hooked method. Type: {retValue.GetType().FullName}");
                throw new Exception($"Unexpected non native argument to hooked method. Type: {retValue.GetType().FullName}");
            }


            // Call callback at controller
            HookResponse hookCallbackResults = reverseCommunicator.InvokeHookCallback(token, stackTrace, Thread.CurrentThread.ManagedThreadId, retValueOora, remoteParams);

            return hookCallbackResults;
        }

        public override object ResolveHookReturnValue(ObjectOrRemoteAddress oora)
        {
            if (!oora.IsRemoteAddress)
                return PrimitivesEncoder.Decode(oora.EncodedObject, oora.Type);

            return oora.RemoteAddress;
        }

        protected override string MakeTypesResponse(ScubaDiverMessage req)
        {
            string importerModule = req.QueryString.Get("importer_module");
            if (string.IsNullOrWhiteSpace(importerModule))
                importerModule = null;

            string typeFilter = req.QueryString.Get("type_filter");
            if (string.IsNullOrWhiteSpace(typeFilter))
                return QuickError("Missing parameter 'type_filter'. Try this: /types?type_filter=*");
            ParseFullTypeName(typeFilter, out var assemblyFilter, out typeFilter);

            Predicate<string> typeFilterPredicate = Filter.CreatePredicate(typeFilter);
            Predicate<string> moduleFilterPredicate = Filter.CreatePredicate(assemblyFilter);
            MsvcModuleFilter msvcModuleFilter = new MsvcModuleFilter()
            {
                NamePredicate = moduleFilterPredicate,
                ImportingModule = importerModule
            };

            IReadOnlyList<MsvcTypeStub> matchingTypes = _typesManager.GetTypes(msvcModuleFilter, typeFilterPredicate);

            List<TypesDump.TypeIdentifiers> types = new();
            foreach (MsvcTypeStub typeStub in matchingTypes)
            {
                string assembly = typeStub.TypeInfo.ModuleName;
                string fullTypeName = typeStub.TypeInfo.FullTypeName;
                // TODO: We might have multiple vftable addresses...
                ulong? xoredVftable = (typeStub.TypeInfo as FirstClassTypeInfo)?.XoredVftableAddress;
                types.Add(new TypesDump.TypeIdentifiers(assembly, fullTypeName, xoredVftable));
            }

            TypesDump dump = new()
            {
                Types = types
            };
            return JsonConvert.SerializeObject(dump);
        }

        protected override string MakeTypeResponse(ScubaDiverMessage req)
        {
            
            string body = req.Body;
            TypeDumpRequest request;

            if (!string.IsNullOrEmpty(body))
            {
                
                request = JsonConvert.DeserializeObject<TypeDumpRequest>(body);
                
                if (request == null)
                {
                    return QuickError("Failed to deserialize body");
                }
            }
            else
            {
                
                // Try to parse from query string parameters
                string xoredMethodTableAddressStr = req.QueryString.Get("XoredMethodTableAddress");
                string typeFullName = req.QueryString.Get("TypeFullName");
                string assembly = req.QueryString.Get("Assembly");

                // Check if at least one required parameter is provided
                if (string.IsNullOrEmpty(xoredMethodTableAddressStr) && string.IsNullOrEmpty(typeFullName))
                {
                    return QuickError("Missing body or required query parameters (MethodTableAddress or TypeFullName)");
                }

                // Parse MethodTableAddress if provided
                long xoredMethodTableAddress = 0;
                if (!string.IsNullOrEmpty(xoredMethodTableAddressStr))
                {
                    if (!long.TryParse(xoredMethodTableAddressStr, out xoredMethodTableAddress))
                    {
                        return QuickError("Parameter 'MethodTableAddress' could not be parsed as long");
                    }
                }

                // Create request from query parameters
                request = new TypeDumpRequest
                {
                    XoredMethodTableAddress = (ulong)xoredMethodTableAddress,
                    TypeFullName = typeFullName,
                    Assembly = assembly
                };
            }

            TypeDump dump;
            // XoredMethodTableAddress == 0 means no method table was provided; prefer TypeFullName+Assembly
            if (request.XoredMethodTableAddress == FirstClassTypeInfo.XorMask)
            {
                Logger.Debug("[!!!] WARNING: Xored Method Table Address is 0 after XOR. But we also expect before-xor to be 0. Something up.");
            }

            if (request.XoredMethodTableAddress != 0)
            {
                dump = GetTypeDump((nuint)request.XoredMethodTableAddress);
            }
            else
            {
                dump = GetRttiType(request.TypeFullName, request.Assembly);
            }

            if (dump != null)
            {
                return JsonConvert.SerializeObject(dump);
            }

            return QuickError("Failed to find type in searched assemblies");
        }

        private TypeDump GetTypeDump(nuint xoredMethodTableAddress)
        {
            
            MsvcTypeStub stub = _typesManager.GetType(xoredMethodTableAddress);
            
            MsvcType matchingType = stub?.Upgrade();
            
            if (matchingType == null)
                return null;

            TypeDump res = TypeDumpFactory.ConvertMsvcTypeToTypeDump(matchingType);
            
            return res;
        }

        private TypeDump GetTypeDump(string rawAssemblyFilter, string rawTypeFilter)
        {
            Predicate<string> moduleNameFilter = Filter.CreatePredicate(rawAssemblyFilter);
            Predicate<string> typeFilter = Filter.CreatePredicate(rawTypeFilter);
            MsvcType matchingType = _typesManager.GetType(moduleNameFilter, typeFilter)?.Upgrade();
            if (matchingType == null)
                return null;
            return TypeDumpFactory.ConvertMsvcTypeToTypeDump(matchingType);
        }

        private TypeDump GetRttiType(string rawTypeFilter, string assembly = null)
        {
            if (string.IsNullOrEmpty(rawTypeFilter))
            {
                throw new Exception("Missing parameter 'TypeFullName'");
            }

            ParseFullTypeName(rawTypeFilter, out var rawAssemblyFilter, out rawTypeFilter);
            if (!string.IsNullOrEmpty(assembly))
            {
                rawAssemblyFilter = assembly;
            }

            TypeDump dump = GetTypeDump(rawAssemblyFilter, rawTypeFilter);
            return dump;
        }

        protected override string MakeHeapResponse(ScubaDiverMessage arg)
        {
            // Since trickster works on copied memory, we must refresh it so it copies again
            // the updated heap's state between invocations.
            RefreshRuntimeInternal(true);

            string rawFilter = arg.QueryString.Get("type_filter");
            ParseFullTypeName(rawFilter, out var rawAssemblyFilter, out var rawTypeFilter);

            Predicate<string> typeFilter = Filter.CreatePredicate(rawTypeFilter);
            Predicate<string> moduleNameFilter = Filter.CreatePredicate(rawAssemblyFilter);
            IEnumerable<MsvcTypeStub> matchingType = _typesManager.GetTypes(moduleNameFilter, typeFilter);

            //
            // Heap Search using Trickster
            //
            HeapDump output = new HeapDump();
            Logger.Debug($"[{DateTime.Now}] Starting Trickster Scan for class instances.");
            Dictionary<FirstClassTypeInfo, IReadOnlyCollection<ulong>> hits = _typesManager.Scan(matchingType);
            Logger.Debug($"[{DateTime.Now}] Trickster Scan finished with {hits.SelectMany(kvp => kvp.Value).Count()} results");
            foreach (var typeInstancesKvp in hits)
            {
                FirstClassTypeInfo typeInfo = typeInstancesKvp.Key;
                foreach (nuint address in typeInstancesKvp.Value.Select(l => (nuint)l))
                {
                    HeapDump.HeapObject ho = new HeapDump.HeapObject()
                    {
                        Address = address,
                        XoredMethodTable = typeInfo.XoredVftableAddress,
                        XorMask = FirstClassTypeInfo.XorMask,
                        Type = typeInfo.FullTypeName
                    };
                    output.Objects.Add(ho);
                }
            }

            // Instances recorded by the offensive GC's constructor hooks (modules enabled through /gc)
            foreach (var kvp in _offensiveGC.ClassInstances.Where(kvp => moduleNameFilter(kvp.Key)))
            {
                string module = kvp.Key;
                foreach (var kvp2 in kvp.Value.Where(kvp2 => typeFilter(kvp2.Key)))
                {
                    string className = kvp2.Key;
                    foreach (nuint address in kvp2.Value)
                    {
                        HeapDump.HeapObject ho = new HeapDump.HeapObject()
                        {
                            Address = address,
                            Type = $"{module}!{className}"
                        };
                        output.Objects.Add(ho);
                    }
                }
            }

            return JsonConvert.SerializeObject(output);
        }

        private static void ParseFullTypeName(string rawFilter, out string rawAssemblyFilter, out string rawTypeFilter)
        {
            rawAssemblyFilter = "*";
            rawTypeFilter = rawFilter;
            if (rawFilter.Contains('!'))
            {
                var splitted = rawFilter.Split('!');
                rawAssemblyFilter = splitted[0];
                rawTypeFilter = splitted[1];
            }
        }

        protected override string MakeObjectResponse(ScubaDiverMessage arg)
        {
            string objAddrStr = arg.QueryString.Get("address");
            string fullTypeName = arg.QueryString.Get("type_name");
            bool hashCodeFallback = arg.QueryString.Get("hashcode_fallback").ToUpper() == "TRUE";
            string hashCodeStr = arg.QueryString.Get("hashcode");
            int userHashcode = 0;
            if (objAddrStr == null)
            {
                return QuickError("Missing parameter 'address'");
            }
            if (!ulong.TryParse(objAddrStr, out var objAddr))
            {
                return QuickError("Parameter 'address' could not be parsed as ulong");
            }
            if (hashCodeFallback)
            {
                if (!int.TryParse(hashCodeStr, out userHashcode))
                {
                    return QuickError("Parameter 'hashcode_fallback' was 'true' but the hashcode argument was missing or not an int");
                }
            }
            // Every object returned is pinned, whether or not the client asked for it: an unpinned address can be
            // freed and reused at any moment.
            if (_offensiveGcInitError != null)
                return QuickError("Can't pin objects: the offensive GC failed to initialize: " + _offensiveGcInitError.Message);

            try
            {
                // Check if the object is already frozen
                if (_freezer.IsFrozen(objAddr))
                {
                    ObjectDump alreadyFrozenObjDump = new ObjectDump()
                    {
                        Type = fullTypeName,
                        RetrivalAddress = objAddr,
                        PinnedAddress = objAddr,
                        HashCode = 0x0bad0bad
                    };
                    return JsonConvert.SerializeObject(alreadyFrozenObjDump);
                }

                // Search by vftable
                // TODO: Wrong for x86
                ulong xoredVftable = (ulong)Marshal.ReadInt64(new IntPtr((long)objAddr)) ^ FirstClassTypeInfo.XorMask;
                MsvcType matchingType = _typesManager.GetType((nuint)xoredVftable)?.Upgrade();
                if (matchingType == null)
                {
                    // Search by name instead
                    ParseFullTypeName(fullTypeName, out string assemblyFilter, out string typeFilter);
                    Predicate<string> typeFilterPredicate = Filter.CreatePredicate(typeFilter);
                    Predicate<string> moduleFilterPredicate = Filter.CreatePredicate(assemblyFilter);
                    matchingType = _typesManager.GetType(moduleFilterPredicate, typeFilterPredicate)?.Upgrade();
                    if (matchingType == null)
                    {
                        throw new Exception("Failed to resolve RTTI type by neither name not vftable value.");
                    }
                }
                Rtti.TypeInfo typeInfo = matchingType.TypeInfo;

                _freezer.Pin(objAddr, typeInfo);

                ObjectDump od = new ObjectDump()
                {
                    Type = typeInfo.FullTypeName,
                    RetrivalAddress = objAddr,
                    PinnedAddress = objAddr,
                    HashCode = 0x0bad0bad
                };
                return JsonConvert.SerializeObject(od);
            }
            catch (Exception e)
            {
                return QuickError("Failed Getting the object for the user. Error: " + e.Message);
            }
        }

        protected override string MakeCreateObjectResponse(ScubaDiverMessage arg)
        {
            return QuickError("Not Implemented");
        }

        protected override string MakeInvokeResponse(ScubaDiverMessage arg)
        {
            if (string.IsNullOrEmpty(arg.Body))
                return QuickError("Missing body");

            var request = JsonConvert.DeserializeObject<InvocationRequest>(arg.Body);
            if (request == null)
                return QuickError("Failed to deserialize body");
            nuint objAddress = (nuint)request.ObjAddress;
            bool isStaticCall = objAddress == 0;

            // Need to figure target type.
            ParseFullTypeName(request.TypeFullName, out string rawAssemblyFilter, out string rawTypeFilter);
            MsvcTypeStub msvcTypeStub = _typesManager.GetType(rawAssemblyFilter, rawTypeFilter);
            if (msvcTypeStub == null)
                return QuickError($"Couldn't find type {request.TypeFullName}");
            MsvcType msvcType = msvcTypeStub.Upgrade();
            // Check if we have this objects in our pinned pool
            // TODO: Pull from freezer?

            //
            // We have our target and it's Type Dump. Now look for a matching overload for the
            // function to invoke.
            //
            List<object> paramsList = new();
            if (request.Parameters.Any())
            {
                paramsList = request.Parameters.Select(ParseParameterObject).ToList();
            }

            // Search the method/ctor with the matching signature
            // For static methods, we don't add 1 to paramsList.Count (no 'this' pointer)
            

            int expectedArgCount = isStaticCall ? paramsList.Count : paramsList.Count + 1;
            List<MsvcMethod> overloads =
                msvcType.GetMethods()
                .Where(m => m.Name == request.MethodName || m.UndecoratedFunc.DecoratedName == request.MethodName)
                .Where(m => m.UndecoratedFunc.NumArgs == expectedArgCount)
                .ToList();

            if (overloads.Count == 0)
            {
                Logger.Debug($"[MsvcDiver] Failed to Resolved method :/");
                var sameName = msvcType.GetMethods()
                    .Where(m => m.Name == request.MethodName || m.UndecoratedFunc.DecoratedName == request.MethodName)
                    .Select(m => $"{m.UndecoratedFunc.DecoratedName} (args incl. this: {m.UndecoratedFunc.NumArgs})")
                    .ToList();
                string details = sameName.Any()
                    ? $" Methods with that name exist but none takes {expectedArgCount} args (incl. 'this' for instance calls): {string.Join("; ", sameName)}"
                    : " No method with that name (plain or mangled) exists on the type.";
                return QuickError($"Couldn't find method {request.MethodName} in type {request.TypeFullName}.{details}");
            }
            if (overloads.Count > 1)
            {
                Logger.Debug($"[MsvcDiver] Failed to Resolved method :/");
                string candidates = string.Join("; ", overloads.Select(m => m.UndecoratedFunc.DecoratedName));
                return QuickError($"Too many matches for {request.MethodName} in type {request.TypeFullName}. Got: {overloads.Count}. " +
                                  $"Pass the mangled (decorated) name instead to pick one. Candidates: {candidates}");
            }
            UndecoratedFunction method = overloads.Single().UndecoratedFunc;
            if (ReturnsClassByValue(method.DecoratedName))
                return QuickError($"{request.MethodName} returns a class by value ({method.RetType}), which can't be called from outside yet");


            // Verify that the method's static nature matches our call type
            bool methodIsStatic = false;
            if (method is UndecoratedExportedFunc exportedFunc)
            {
                methodIsStatic = exportedFunc.IsStatic;
            }
            
            // Check consistency: if we're calling static, the method should be static, and vice versa
            if (isStaticCall && !methodIsStatic)
            {
                return QuickError($"Attempted to call method {request.MethodName} as static, but it is an instance method.");
            }
            if (!isStaticCall && methodIsStatic)
            {
                return QuickError($"Attempted to call method {request.MethodName} as instance method, but it is static.");
            }

            List<UndecoratedFunction> typeFuncs = msvcType.GetMethods().Select(msvcMethod => msvcMethod.UndecoratedFunc).ToList();
            UndecoratedFunction targetMethod = typeFuncs.SingleOrDefault(m => m.DecoratedName == method.DecoratedName);
            if (targetMethod == null)
            {
                // Extend search to other types. Useful when:
                //  * The method is inherited and hence found under another type's name.
                //  * The object was casted from one module to another: module_1!class_name -> module_2!class_name
                //
                // Extracting the "owning" type of the method, which we now assume is different then the object's type.
                // Turning `namespace::method_owner_type::func` to `namespace::method_owner_type`
                string methodFullName = method.UndecoratedFullName;
                string methodOwnerTypeFullName = methodFullName.Substring(0, methodFullName.LastIndexOf(method.UndecoratedName)).TrimEnd(':');

                ParseFullTypeName(methodOwnerTypeFullName, out string methodOwnerModuleName, out string methodOwnerTypeName);
                MsvcType methodOwnerType = _typesManager.GetType(methodOwnerModuleName, methodOwnerTypeName).Upgrade();

                typeFuncs = methodOwnerType.GetMethods().Select(msvcMethod => msvcMethod.UndecoratedFunc).ToList();
                targetMethod = typeFuncs.SingleOrDefault(m => m.DecoratedName == method.DecoratedName);
                if (targetMethod != null)
                {
                    // Found the target function in a PARENT/DIFFERENT type!
                }
                else
                {
                    return QuickError($"Could not find method {targetMethod} in either {msvcType.Name} nor {methodOwnerType}");
                }
            }

            //
            // Turn target method into an invoke-able delegate
            //

            // Floating point values are returned in another register than all others
            Type retType = method.RetType.ToLowerInvariant() switch
            {
                "void" => typeof(void),
                "float" => typeof(float),
                "double" => typeof(double),
                _ => typeof(nuint)
            };
            int floatsBitmap = NativeDelegatesFactory.GetFloatsBitmap(method.ArgTypes, p => p == "float" || p == "double");
            var delegateType = NativeDelegatesFactory.GetDelegateType(retType, method.NumArgs.Value, floatsBitmap);
            var methodPtr = Marshal.GetDelegateForFunctionPointer(new IntPtr((long)targetMethod.Address), delegateType);

            //
            // Prepare parameters
            //
            object[] invocationArgs = new object[method.NumArgs.Value];
            int argStartIndex = 0;
            
            // For instance methods, add the object address as the first parameter ('this' pointer)
            if (!isStaticCall)
            {
                invocationArgs[0] = objAddress;
                argStartIndex = 1;
            }
            
            for (int i = 0; i < paramsList.Count; i++)
            {
                var decodedParam = paramsList[i];
                if (decodedParam is float || decodedParam is double)
                {
                    double doubleParam = (double)Convert.ToDouble(decodedParam);
                    invocationArgs[i + argStartIndex] = doubleParam;
                }
                else
                {
                    nuint nuintParam = 0;
                    if (decodedParam is UIntPtr uptr)
                    {
                        nuintParam = (nuint)uptr;
                    }
                    else if (decodedParam is IntPtr iptr)
                    {
                        nuintParam = (nuint)(long)iptr;
                    }
                    else if (decodedParam != null)
                    {
                        try
                        {
                            nuintParam = (nuint)(Convert.ToUInt64(decodedParam));
                        }
                        catch (System.OverflowException)
                        {
                            // If this is a negative number, we need to cast 
                            // first to long, then to nuint.
                            long longParam = Convert.ToInt64(decodedParam);
                            nuintParam = (nuint)(longParam);
                        }
                    }

                    invocationArgs[i + argStartIndex] = nuintParam;
                }
            }

            //
            // Invoke target
            //
            bool resIsDouble = false;
            nuint? resultsNuint = null;
            double? resultsDouble = null;
            try
            {
                object resultsObj = methodPtr.DynamicInvoke(invocationArgs);
                if (resultsObj is float)
                {
                    resultsDouble = (float)resultsObj;
                    resIsDouble = true;
                }
                else if (resultsObj is double)
                {
                    resultsDouble = (double)resultsObj;
                    resIsDouble = true;
                }
                else
                {
                    resultsNuint = resultsObj as nuint?;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug("[MakeInvokeResponse] Threw an exception and we CAUGHT it. Ex: " + ex);
                throw new AggregateException(ex);
            }

            //
            // Prepare invocation results for response
            //
            MsvcTypeStub returnTypeDump = null;
            if (!resIsDouble)
            {
                // TODO: The '::' check is a hack to determine if it's a pointer.
                // Types don't have to be defined within a namespace, so this is not a good check.
                if (targetMethod.RetType.Contains("::") && /*Is a pointer */ targetMethod.RetType.EndsWith("*"))
                {
                    string normalizedRetType = method.RetType[..^1]; // Remove '*' suffix
                    ParseFullTypeName(normalizedRetType, out var retTypeAssemblyFilter, out var retTypeFilter);
                    Predicate<string> moduleNameFilter = Filter.CreatePredicate(retTypeAssemblyFilter);
                    Predicate<string> typeNameFilter = Filter.CreatePredicate(retTypeFilter);
                    returnTypeDump = _typesManager.GetType(moduleNameFilter, typeNameFilter);
                    if (returnTypeDump == null)
                    {
                        // Retry with "importing module filter" (Will only help if we found TOO MANY results, and not zero)
                        MsvcModuleFilter moduleFilter = new MsvcModuleFilter()
                        {
                            NamePredicate = moduleNameFilter,
                            ImportingModule = msvcType.Module.Name
                        };
                        returnTypeDump = _typesManager.GetType(moduleFilter, typeNameFilter);
                        if (returnTypeDump == null)
                        {
                            // Maybe it's just our current type
                            if (typeNameFilter(msvcTypeStub.TypeInfo.NamespaceAndName))
                            {
                                returnTypeDump = msvcTypeStub;
                            }
                        }
                    }
                }
            }

            InvocationResults invocResults;
            // Need to return the results. If it's primitive we'll encode it
            // If it's non-primitive we pin it and send the address.
            ObjectOrRemoteAddress returnValue;
            if (resIsDouble)
            {
                returnValue = ObjectOrRemoteAddress.FromObj(resultsDouble);
            }
            else if (returnTypeDump == null || resultsNuint is null or 0)
            {
                if (returnTypeDump != null || resultsNuint == null)
                {
                    // This is a null pointer
                    returnValue = ObjectOrRemoteAddress.Null;
                }
                else
                {
                    // This is (probably) not a pointer. Hopefully just a primitive.
                    if (resIsDouble)
                        returnValue = ObjectOrRemoteAddress.FromObj(resultsDouble);
                    else
                        returnValue = ObjectOrRemoteAddress.FromObj(resultsNuint);
                }
            }
            else
            {
                MsvcType matchingType = returnTypeDump?.Upgrade();
                if (matchingType == null) // TODO: This is dead code, I think
                {
                    // This vftable resolution USED to work, but I think it broke in the great "types" refactor.
                    // TODO: Wrong for x86
                    ulong xoredVftable = (ulong)Marshal.ReadInt64(new IntPtr((long)resultsNuint.Value)) ^ FirstClassTypeInfo.XorMask;
                    _typesManager.GetType((nuint)xoredVftable)?.Upgrade();
                }
                Rtti.TypeInfo retTypeInfo = matchingType?.TypeInfo;

                if (retTypeInfo != null)
                {
                    returnValue = ObjectOrRemoteAddress.FromToken(resultsNuint.Value, retTypeInfo.FullTypeName);
                }
                else
                {
                    returnValue = ObjectOrRemoteAddress.FromObj(resultsNuint);
                }
            }

            invocResults = new InvocationResults()
            {
                VoidReturnType = false,
                ReturnedObjectOrAddress = returnValue
            };

            return JsonConvert.SerializeObject(invocResults);
        }

        private object ParseParameterObject(ObjectOrRemoteAddress param)
        {
            switch (param)
            {
                case { IsNull: true }:
                    return null;
                case { IsType: true }:
                    throw new NotImplementedException(
                        "A ObjectOrRemoteAddress with IsType=True was sent to a MSVC Diver.");
                case { IsRemoteAddress: false }:
                    return PrimitivesEncoder.Decode(param.EncodedObject, param.Type);
                case { IsRemoteAddress: true }:
                    // Look in freezer?
                    //if (_freezer.TryGetPinnedObject(param.RemoteAddress, out object pinnedObj))
                    {
                        return param.RemoteAddress;
                    }
            }

            throw new NotImplementedException(
                $"Don't know how to parse this parameter into an object of type `{param.Type}`");
        }

        protected override string MakeGetFieldResponse(ScubaDiverMessage arg)
        {
            return QuickError("Not Implemented");
        }

        protected override string MakeSetFieldResponse(ScubaDiverMessage arg)
        {
            return QuickError("Not Implemented");
        }

        protected override string MakeArrayItemResponse(ScubaDiverMessage arg)
        {
            return QuickError("Not Implemented");
        }

        /// <summary>
        /// Such functions get a hidden argument: where to put the result. "?A" followed by V, U or T (class, struct,
        /// union) in the place of the return type is how MSVC mangles them. Pointers and references look different.
        /// </summary>
        private static bool ReturnsClassByValue(string mangledName) =>
            mangledName != null && System.Text.RegularExpressions.Regex.IsMatch(mangledName, @"@@[A-Z]{2,4}\?[A-D][VUT]");

        protected override string MakeUnpinResponse(ScubaDiverMessage arg)
        {
            if (!ulong.TryParse(arg.QueryString.Get("address"), out ulong address))
                return QuickError("Missing parameter 'address'");
            // An object its owner already deleted stays in memory: running its destructor now, long after its owner is
            // gone, is more dangerous than leaking it.
            return _freezer.Unpin(address) ? "{\"status\":\"OK\"}" : QuickError("Object at given address wasn't pinned");
        }

        protected override string MakeRegisterCustomFunctionResponse(ScubaDiverMessage arg)
        {
            string body = arg.Body;
            if (string.IsNullOrEmpty(body))
            {
                return QuickError("Missing body");
            }

            var request = JsonConvert.DeserializeObject<RegisterCustomFunctionRequest>(body);
            if (request == null)
            {
                return QuickError("Failed to deserialize body");
            }

            Logger.Debug($"[MsvcDiver][MakeRegisterCustomFunctionResponse] Registering custom function: {request.FunctionName} on type {request.ParentTypeFullName}");

            try
            {
                // Extract parameter type names from the request
                string[] argTypeFullNames = request.Parameters?.Select(p => p.TypeFullName).ToArray() ?? Array.Empty<string>();

                bool success = _typesManager.RegisterCustomFunction(
                    request.ParentTypeFullName,
                    request.ParentAssembly,
                    request.FunctionName,
                    request.ModuleName,
                    request.Offset,
                    request.ReturnTypeFullName,
                    argTypeFullNames);

                if (!success)
                {
                    RegisterCustomFunctionResponse failResponse = new RegisterCustomFunctionResponse
                    {
                        Success = false,
                        ErrorMessage = "Failed to register custom function"
                    };
                    return JsonConvert.SerializeObject(failResponse);
                }

                // Create a TypeMethod dump from the registered function
                TypeDump.TypeMethod methodDump = new TypeDump.TypeMethod
                {
                    Name = request.FunctionName,
                    DecoratedName = request.FunctionName,
                    UndecoratedFullName = request.FunctionName,
                    ReturnTypeFullName = request.ReturnTypeFullName,
                    ReturnTypeAssembly = request.ReturnTypeAssembly,
                    ReturnTypeName = request.ReturnTypeFullName,
                    Visibility = "Public",
                    Attributes = 0,
                    Parameters = request.Parameters?.Select((p, idx) => new TypeDump.TypeMethod.MethodParameter
                    {
                        Name = p.Name ?? $"a{idx}",
                        FullTypeName = p.TypeFullName,
                        TypeName = p.TypeFullName,
                        Assembly = p.Assembly
                    }).ToList() ?? new List<TypeDump.TypeMethod.MethodParameter>()
                };

                RegisterCustomFunctionResponse response = new RegisterCustomFunctionResponse
                {
                    Success = true,
                    ErrorMessage = null,
                    RegisteredMethod = methodDump
                };

                return JsonConvert.SerializeObject(response);
            }
            catch (Exception ex)
            {
                Logger.Debug($"[MsvcDiver][MakeRegisterCustomFunctionResponse] Exception: {ex}");
                RegisterCustomFunctionResponse response = new RegisterCustomFunctionResponse
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };
                return JsonConvert.SerializeObject(response);
            }
        }

        public override void Dispose()
        {
            _monitorEndpoints = false;
            _typesManager?.Dispose();
        }

        protected override ulong ResolveInstanceAddress(object instance)
        {
            if (instance == null)
                return 0;

            // For MSVC/native objects, check if it's a NativeObject
            if (instance is NativeObject nativeObj)
            {
                return nativeObj.Address;
            }
            throw new ArgumentException("Object is not a NativeObject: " + instance.GetType().FullName);
        }

    }
}
