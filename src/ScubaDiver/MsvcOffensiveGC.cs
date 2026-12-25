using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ScubaDiver.Hooking;
using DetoursNet;
using ScubaDiver.API.Hooking;
using ScubaDiver.Rtti;
using System.Collections.Concurrent;
using NtApiDotNet.Win32;
using Windows.Win32;

namespace ScubaDiver
{
    public class NamedDict<T> : Dictionary<string, T>
    {
        public NamedDict<T> DeepCopy()
        {
            NamedDict<T> res = new NamedDict<T>();
            if (typeof(T) == typeof(NamedDict<>))
            {
                var innerDeepCopy = typeof(NamedDict<>).GetMethod(nameof(DeepCopy));
                foreach (KeyValuePair<string, T> keyValuePair in this)
                {
                    res[keyValuePair.Key] = (T)innerDeepCopy.Invoke(keyValuePair.Value, Array.Empty<object>());
                }
            }
            else
            {
                // Easy mode
                foreach (KeyValuePair<string, T> keyValuePair in this)
                {
                    res[keyValuePair.Key] = keyValuePair.Value;
                }
            }
            return res;
        }
    }

    internal static class FreeFinder
    {
        public static Dictionary<ModuleInfo, DllExport> Find(List<UndecoratedModule> modules, string name)
        {
            void ProcessSingleModule(UndecoratedModule module,
                Dictionary<ModuleInfo, DllExport> workingDict)
            {
                if (!module.TryGetRegularTypelessFunc(name, out List<NtApiDotNet.Win32.DllExport> methodGroup))
                    return;

                var firstPtr = methodGroup.Single();

                workingDict[module.ModuleInfo] = firstPtr;
                // TODO: Am I missing matches if there are multiple exports called 'free'?
                return;
            }

            Dictionary<ModuleInfo, DllExport> res = new();
            foreach (UndecoratedModule module in modules)
            {
                ProcessSingleModule(module, res);
            }
            return res;
        }
    }


    internal class MsvcOffensiveGC
    {
        private string operatorNewName = "operator new";
        private static HashSet<string> _alreadyHookedDecorated = new();

        // Object Tracking
        private static readonly object _classToInstancesLock = new();
        private static readonly NamedDict<NamedDict<HashSet<nuint>>> _moduleToClasses = new();
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, HashSet<nuint>>> ClassInstances
        {
            get
            {
                lock (_classSizesLock)
                {
                    return _moduleToClasses.ToDictionary(kvp => kvp.Key,
                            kvp =>
                                (IReadOnlyDictionary<string, HashSet<nuint>>)kvp.Value.ToDictionary(
                                    kvp2 => kvp2.Key,
                                    kvp2 => new HashSet<nuint>(kvp2.Value)));
                }
            }
        }

        // Size Match-Making
        private static readonly object _addressToSizeLock = new();
        private static readonly LimitedSizeDictionary<nuint, nuint> _addressToSize = new(1000);
        private static readonly object _classSizesLock = new();
        private static readonly NamedDict<nuint> _classSizes = new();
        public IReadOnlyDictionary<string, nuint> ClassSizes
        {
            get
            {
                lock (_classSizesLock)
                {
                    return _classSizes.DeepCopy();
                }
            }
        }
        public IReadOnlyDictionary<nuint, nuint> AddressesSizes
        {
            get
            {
                lock (_addressToSizeLock)
                {
                    return _addressToSize.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                }
            }
        }

        private List<UndecoratedModule> _alreadyHookedModules = new List<UndecoratedModule>();
        public void HookModule(UndecoratedModule module) => HookModules(new List<UndecoratedModule>() { module });
        public void HookModules(List<UndecoratedModule> modules)
        {
            modules = modules.Where(m => !_alreadyHookedModules.Contains(m)).ToList();

            Dictionary<TypeInfo, UndecoratedFunction> initMethods = GetAutoClassInit2Funcs(modules);
            Dictionary<TypeInfo, List<UndecoratedFunction>> ctors = GetCtors(modules);
            Dictionary<TypeInfo, List<UndecoratedFunction>> dtors = GetDtors(modules);
            Dictionary<string, List<UndecoratedFunction>> newOperators = GetNewOperators(modules);

            HookAutoClassInit2Funcs(initMethods);
            HookCtors(ctors);
            HookDtors(dtors);
            HookNewOperators(newOperators);

            _alreadyHookedModules.AddRange(modules);
        }

        // +--------------------------------------------+
        // | Pinning protection: free hooks, dtor hooks |
        // +--------------------------------------------+

        private static readonly object _protectionLock = new();
        // Modules whose `free` imports were already considered (hooked or found not to import `free`), by base address.
        private readonly HashSet<nuint> _freeHookedModules = new();
        // Types whose destructors were hooked so pinned instances are not destroyed.
        private readonly HashSet<TypeInfo> _dtorProtectedTypes = new();
        private bool _helperLoaded;

        private void EnsureHelperLoaded()
        {
            if (_helperLoaded)
                return;
            // Load the C++ helper from the diver's directory before touching any `MsvcOffensiveGcHelper` P/Invoke,
            // otherwise those fail with "Failed to load DLL".
            string assmDir = System.IO.Path.GetDirectoryName(typeof(MsvcOffensiveGC).Assembly.Location);
            string helperPath = System.IO.Path.Combine(assmDir, "MsvcOffensiveGcHelper.dll");
            FreeLibrarySafeHandle res = PInvoke.LoadLibrary(helperPath);
            if (res.IsInvalid)
                throw new Exception($"LoadLibrary failed for {helperPath}");
            _helperLoaded = true;
        }

        /// <summary>
        /// Routes the `free` imports of every module that wasn't handled yet through the C++ helper, which refuses to
        /// free pinned addresses. Cheap when no new modules were loaded since the last call.
        /// The diver's own modules and the .NET runtime's are left alone: pinned objects belong to the target.
        /// </summary>
        public void HookFreeFuncsInAllModules(List<UndecoratedModule> allModules)
        {
            lock (_protectionLock)
            {
                EnsureHelperLoaded();

                List<UndecoratedModule> newModules = allModules
                    .Where(m => !_freeHookedModules.Contains(m.ModuleInfo.BaseAddress))
                    .ToList();
                if (newModules.Count == 0)
                    return;

                HashSet<nuint> excluded = GetDiverAndRuntimeModuleBases();
                // Strategy:
                // --------
                // Free functions are exported from the CRT DLLs.
                // Our target modules call one of those whenever they free memory.
                // We hook the IAT of each target module to point to our proxy function.
                // The proxy function (from the C++ helper) takes care of monitoring for "frozen" objects
                // and prevents them from being deallocated.
                var exportedFreeFuncs = new Dictionary<string, List<DllExport>>();
                foreach (string funcName in new[] { "free", "_free", "_free_dbg" })
                    exportedFreeFuncs[funcName] = GetAllExportedFreeFuncs(allModules, funcName).Values.ToList();

                int hooked = 0;
                foreach (UndecoratedModule module in newModules)
                {
                    _freeHookedModules.Add(module.ModuleInfo.BaseAddress);
                    if (excluded.Contains(module.ModuleInfo.BaseAddress))
                        continue;
                    foreach (var kvp in exportedFreeFuncs)
                    {
                        foreach (DllExport freeFunc in kvp.Value)
                        {
                            IntPtr proxyPtr = MsvcOffensiveGcHelper.GetOrAddReplacement((IntPtr)freeFunc.Address);
                            // Succeeds only if this module imports this exact function; a module imports each
                            // variant from at most one CRT.
                            if (Loader.HookIAT((IntPtr)(ulong)module.ModuleInfo.BaseAddress, (IntPtr)freeFunc.Address, proxyPtr))
                            {
                                hooked++;
                                break;
                            }
                        }
                    }
                }
                Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Hooked {hooked} `free` imports in {newModules.Count} new modules");
            }
        }

        private static HashSet<nuint> GetDiverAndRuntimeModuleBases()
        {
            string diverDir = System.IO.Path.GetDirectoryName(typeof(MsvcOffensiveGC).Assembly.Location);
            string runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            HashSet<nuint> res = new();
            foreach (ProcessModule pm in Process.GetCurrentProcess().Modules)
            {
                string path = pm.FileName ?? "";
                if (path.StartsWith(diverDir, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(runtimeDir, StringComparison.OrdinalIgnoreCase))
                {
                    res.Add((nuint)(ulong)pm.BaseAddress);
                }
            }
            return res;
        }

        /// <summary>
        /// Hooks the destructors of <paramref name="type"/>, so a pinned instance isn't destroyed when its owner
        /// deletes it (the `free` hooks only keep its memory). Done per type, when an instance is first pinned.
        /// Two functions are hooked:
        ///  * The exported destructor (~MyClass), for direct destructor calls.
        ///  * The deleting destructor: the vftable slot that `delete` calls through a base pointer. It destroys and
        ///    frees the object, and usually has ~MyClass inlined, so hooking ~MyClass alone doesn't catch `delete`.
        ///    It isn't exported, so it is found as the slot whose code references ~MyClass
        ///    (see <see cref="FindDeletingDtor"/>).
        /// </summary>
        public void ProtectDtorsOf(UndecoratedModule module, TypeInfo type)
        {
            lock (_protectionLock)
            {
                if (!_dtorProtectedTypes.Add(type))
                    return;
                // The module keys its types by instance, and the pinned object's type may be a different instance
                // describing the same type.
                TypeInfo moduleType = module.Types.FirstOrDefault(t => t.NamespaceAndName == type.NamespaceAndName) ?? type;
                if (!module.TryGetTypeFunc(moduleType, GetDtorName(moduleType), out var typeDtors))
                {
                    Logger.Debug($"[{nameof(MsvcOffensiveGC)}] No exported destructor for {type.FullTypeName}; pinned instances are only protected from `free`");
                    return;
                }
                HookDtors(new Dictionary<TypeInfo, List<UndecoratedFunction>> { [type] = typeDtors });

                foreach (UndecoratedFunction dtor in typeDtors)
                {
                    nuint deletingDtor = FindDeletingDtor(module.ModuleInfo, type, dtor.Address);
                    if (deletingDtor == 0)
                    {
                        Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Deleting destructor of {type.FullTypeName} not found; `delete` will still run its destructor");
                        continue;
                    }
                    var deletingDtorFunc = new UndecoratedInternalFunction(module.ModuleInfo,
                        undecoratedName: $"{type.Name}::`deleting destructor'",
                        undecoratedFullName: $"{type.FullTypeName}::`deleting destructor'",
                        decoratedName: $"{dtor.DecoratedName}`deleting",
                        address: deletingDtor,
                        numArgs: 2, // this, flags
                        retType: "void*");
                    DetoursNetWrapper.Instance.AddHook(type, deletingDtorFunc, UnifiedDtor, HarmonyPatchPosition.Prefix);
                }
            }
        }

        /// <summary>
        /// Finds the vftable slot holding the type's deleting destructor: the slot whose code references the type's
        /// destructor <paramref name="dtorAddress"/>, either calling it or, when it was inlined, passing it to the
        /// array-destruction helper (MSVC's vector deleting destructor does that). Returns 0 if no slot does.
        /// </summary>
        private static unsafe nuint FindDeletingDtor(ModuleInfo module, TypeInfo type, nuint dtorAddress)
        {
            const int MaxSlots = 64;
            const int CodeBytesToSearch = 256;
            // Only polymorphic types have a vftable (and a deleting destructor in it). Use the type's own vftable
            // from RTTI: the pinned object's first bytes are only a vftable pointer if the type is polymorphic.
            if (type is not FirstClassTypeInfo firstClass)
                return 0;
            nuint vftableAddress = firstClass.XoredVftableAddress ^ FirstClassTypeInfo.XorMask;
            nuint moduleEnd = module.BaseAddress + module.Size;
            if (vftableAddress < module.BaseAddress || vftableAddress >= moduleEnd)
                return 0;
            List<(nuint Start, nuint End)> codeRanges = GetExecutableSections(module);
            nuint* vftable = (nuint*)vftableAddress;
            for (int slot = 0; slot < MaxSlots; slot++)
            {
                if ((nuint)(vftable + slot + 1) > moduleEnd)
                    break;
                nuint func = vftable[slot];
                // Every slot points at code in the module. Anything else (a zero, or the RTTI pointer that precedes
                // the next vftable) means we're past the end of this vftable.
                int section = codeRanges.FindIndex(r => func >= r.Start && func < r.End);
                if (section == -1)
                    break;
                if (func == dtorAddress)
                    continue;
                byte* code = (byte*)func;
                int length = (int)Math.Min((ulong)CodeBytesToSearch, (ulong)(codeRanges[section].End - func));
                for (int i = 0; i + 4 <= length; i++)
                {
                    int value = *(int*)(code + i);
                    // x64: a call/jmp rel32 or RIP-relative operand ending at i+4 (as in `lea r9, [~MyClass]`).
                    // x86: the same rel32 for calls, or ~MyClass's absolute address as an immediate.
                    nuint relativeTarget = (nuint)((long)func + i + 4 + value);
                    if (relativeTarget == dtorAddress || (IntPtr.Size == 4 && (nuint)(uint)value == dtorAddress))
                        return func;
                }
            }
            return 0;
        }

        /// <summary>
        /// The address ranges of the module's executable sections, read from its PE headers in memory.
        /// </summary>
        private static unsafe List<(nuint Start, nuint End)> GetExecutableSections(ModuleInfo module)
        {
            const uint IMAGE_SCN_MEM_EXECUTE = 0x20000000;
            const int SectionHeaderSize = 40;
            byte* imageBase = (byte*)module.BaseAddress;
            byte* ntHeaders = imageBase + *(int*)(imageBase + 0x3C); // IMAGE_DOS_HEADER.e_lfanew
            ushort numberOfSections = *(ushort*)(ntHeaders + 4 + 2); // after the signature: FileHeader.NumberOfSections
            ushort sizeOfOptionalHeader = *(ushort*)(ntHeaders + 4 + 16); // FileHeader.SizeOfOptionalHeader
            byte* sectionHeaders = ntHeaders + 4 + 20 + sizeOfOptionalHeader;

            var ranges = new List<(nuint Start, nuint End)>();
            for (int i = 0; i < numberOfSections; i++)
            {
                byte* header = sectionHeaders + i * SectionHeaderSize;
                uint virtualSize = *(uint*)(header + 8);
                uint virtualAddress = *(uint*)(header + 12);
                uint characteristics = *(uint*)(header + 36);
                if ((characteristics & IMAGE_SCN_MEM_EXECUTE) != 0)
                    ranges.Add((module.BaseAddress + virtualAddress, module.BaseAddress + virtualAddress + virtualSize));
            }
            return ranges;
        }

        private static string GetDtorName(TypeInfo type)
        {
            return $"{type.NamespaceAndName}::~{type.Name}";
        }

        private static Dictionary<ModuleInfo, DllExport> GetAllExportedFreeFuncs(List<UndecoratedModule> allModules, string funcName)
        {
            Dictionary<ModuleInfo, DllExport> freeExportedFunctions = FreeFinder.Find(allModules, funcName);
            if (freeExportedFunctions.Count == 0)
            {
                //Logger.Debug($"[{nameof(MsvcOffensiveGC)}] WARNING! '{funcName}' was not found.");
            }
            if (freeExportedFunctions.Count > 1)
            {
                //Logger.Debug($"[{nameof(MsvcOffensiveGC)}] WARNING! Found '{funcName}' in more then 1 module: " + string.Join(", ", freeExportedFunctions.Keys.Select(a => a.Name).ToArray()));
            }
            return freeExportedFunctions;
        }

        private Dictionary<string, List<UndecoratedFunction>> GetNewOperators(List<UndecoratedModule> modules)
        {
            void ProcessSingleModule(UndecoratedModule module,
                Dictionary<string, List<UndecoratedFunction>> workingDict)
            {
                List<UndecoratedFunction> tempList = new List<UndecoratedFunction>();
                //if (module.TryGetTypelessFunc(kMangledNew64, out var methodGroup))
                //{
                //    tempList.AddRange(methodGroup);
                //}

                //if (module.TryGetTypelessFunc(kMangledNewNothrow64, out methodGroup))
                //{
                //    tempList.AddRange(methodGroup);
                //}

                // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Looking for {operatorNewName} in {module.Name}");
                if (module.TryGetUndecoratedTypelessFunc(operatorNewName, out UndecoratedMethodGroup methodGroup))
                {
                    // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] FOUND {operatorNewName} in {module.Name}");
                    tempList.AddRange(methodGroup);
                }
                else
                {
                    Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Did NOT find {operatorNewName} in {module.Name}");
                }

                if (tempList.Any())
                {
                    workingDict[module.Name] = tempList;
                }
            }

            Dictionary<string, List<UndecoratedFunction>> res = new();
            foreach (UndecoratedModule module in modules)
            {
                ProcessSingleModule(module, res);
            }

            return res;
        }
        private Dictionary<TypeInfo, List<UndecoratedFunction>> GetCtors(List<UndecoratedModule> modules)
        {
            string GetCtorName(TypeInfo type)
                => $"{type.NamespaceAndName}::{type.Name}";

            void ProcessSingleModule(UndecoratedModule module,
                Dictionary<TypeInfo, List<UndecoratedFunction>> workingDict)
            {
                foreach (TypeInfo type in module.Types)
                {
                    string ctorName = GetCtorName(type);
                    if (!module.TryGetTypeFunc(type, ctorName, out var ctors))
                        continue;

                    // Found the method group
                    workingDict[type] = ctors;
                }
            }

            Dictionary<TypeInfo, List<UndecoratedFunction>> res = new();
            foreach (UndecoratedModule module in modules)
            {
                ProcessSingleModule(module, res);
            }

            return res;
        }
        private Dictionary<TypeInfo, List<UndecoratedFunction>> GetDtors(List<UndecoratedModule> modules)
        {
            void ProcessSingleModule(UndecoratedModule module,
                Dictionary<TypeInfo, List<UndecoratedFunction>> workingDict)
            {
                foreach (TypeInfo type in module.Types)
                {
                    string dtorName = GetDtorName(type);
                    if (!module.TryGetTypeFunc(type, dtorName, out var dtors))
                        continue;

                    // Found the method group
                    workingDict[type] = dtors;
                }
            }

            Dictionary<TypeInfo, List<UndecoratedFunction>> res = new();
            foreach (UndecoratedModule module in modules)
            {
                ProcessSingleModule(module, res);
            }

            return res;
        }
        private Dictionary<TypeInfo, UndecoratedFunction> GetAutoClassInit2Funcs(List<UndecoratedModule> modules)
        {
            void ProcessSingleModule(UndecoratedModule module,
                Dictionary<TypeInfo, UndecoratedFunction> workingDict)
            {
                foreach (TypeInfo type in module.Types)
                {
                    string methondName = $"{type.Name}::__autoclassinit2";
                    if (!module.TryGetTypeFunc(type, methondName, out var methodGroup))
                        continue;
                    // Found the method group (all overloads with the same name)
                    if (methodGroup.Count != 1)
                    {
                        // Logger.Debug($"Expected exactly one __autoclassinit2 function for type {type.Name}, Found {methodGroup.Count}");
                        continue;
                    }

                    var func = methodGroup.Single();
                    workingDict[type] = func;
                }
            }

            Dictionary<TypeInfo, UndecoratedFunction> res = new();
            foreach (UndecoratedModule module in modules)
            {
                ProcessSingleModule(module, res);
            }

            return res;
        }

        // NEW OPERATORS
        private static void HookNewOperators(Dictionary<string, List<UndecoratedFunction>> newOperators)
        {
            // Hook all new operators
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Starting to hook 'operator new's...");
            int attemptedOperatorNews = 0;
            foreach (var moduleToFuncs in newOperators)
            {
                foreach (var newOperator in moduleToFuncs.Value)
                {
                    attemptedOperatorNews++;
                    // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Hooking 'operator new' at 0x{newOperator.Address:x16} ({newOperator.Module})");

                    //DetoursNetWrapper.Instance.AddHook(newOperator, UnifiedOperatorNew);
                    DetoursNetWrapper.Instance.AddHook(TypeInfo.Dummy, newOperator, UnifiedOperatorNew, HarmonyPatchPosition.Postfix);
                }
            }

            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking 'operator new' s. attempted to hook: {attemptedOperatorNews} funcs");
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking 'operator new' s. DelegateStore.Mine.Count: {DelegateStore.Mine.Count}");
        }
        private static bool UnifiedOperatorNew(object sizeObj, object[] args, ref object retValue)
        {
            if (sizeObj is NativeObject sizeNativeObj && retValue is nuint retNuint)
            {
                nuint size = sizeNativeObj.Address;
                nuint allocatedObjAddress = retNuint;
                RegisterSize(allocatedObjAddress, size);
            }
            else
            {
                // Logger.Debug($"[UnifiedOperatorNew] sizeObj: {sizeObj}");
            }

            return true; // Don't skip original
        }
        private delegate nuint OperatorNewType(nuint size);

        // CTORs
        private static void HookCtors(Dictionary<TypeInfo, List<UndecoratedFunction>> ctors)
        {
            // Hook all ctors
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Starting to hook ctors...");
            int attemptedHookedCtorsCount = 0;
            foreach (var kvp in ctors)
            {
                TypeInfo type = kvp.Key;
                string fullTypeName = $"{type.ModuleName}!{type.Name}";
                foreach (UndecoratedFunction ctor in kvp.Value)
                {
                    // This is a workaround for an unknown parsing bug.
                    // Some ctors are parsed with no args list.
                    if (ctor.ArgTypes == null)
                        continue;

                    // TODO: Expend to ctors with multiple args
                    // NOTE: args are 0 but the 'this' argument is implied (Usually in ecx. Decompilers shows it as the first argument)
                    if (ctor.NumArgs > 4)
                        continue;


                    if (_alreadyHookedDecorated.Contains(ctor.DecoratedName))
                    {
                        // Logger.Debug($"[WARNING] Attempted re-hooking of ctor. UnDecorated: {ctor.UndecoratedFullName} , Decorated: {ctor.DecoratedName}");
                        continue;
                    }
                    _alreadyHookedDecorated.Add(ctor.DecoratedName);


                    if (ctor.NumArgs > 1)
                    {
                        Debug.WriteLine($"[{nameof(MsvcOffensiveGC)}] Skipping hooking CTOR {ctor.UndecoratedFullName} with {ctor.NumArgs} args");
                        continue;
                    }

                    // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Hooking CTOR {ctor.UndecoratedFullName} with {ctor.NumArgs} args");
                    DetoursNetWrapper.Instance.AddHook(type, ctor, UnifiedCtor, HarmonyPatchPosition.Prefix);
                    // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] QUICK EXIT");
                    attemptedHookedCtorsCount++;
                }
            }

            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking ctors. attempted to hook: {attemptedHookedCtorsCount} ctors");
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking ctors. DelegateStore.Mine.Count: {DelegateStore.Mine.Count}");
        }
        public static bool UnifiedCtor(object selfObj, object[] args, ref object retValue)
        {
            if (selfObj is NativeObject self)
            {
                // Logger.Debug($"[UnifiedCtor] self.TypeInfo.Name: {self.TypeInfo.Name}, Addr: 0x{self.Address:x16}");
                RegisterClass(self.Address, self.TypeInfo.ModuleName, self.TypeInfo.Name);
                TryMatchClassToSize(self.Address, self.TypeInfo.FullTypeName);
            }
            else
            {
                // Logger.Debug($"[UnifiedCtor] Args: {args.Length}, Self: <ERROR!>");
            }
            return true; // Call Original
        }

        // DTORS
        private static void HookDtors(Dictionary<TypeInfo, List<UndecoratedFunction>> dtors)
        {
            // Hook all ctors
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Starting to hook dtors...");
            int attemptedHookedCtorsCount = 0;
            foreach (var kvp in dtors)
            {
                TypeInfo type = kvp.Key;
                string fullTypeName = $"{type.ModuleName}!{type.Name}";
                foreach (UndecoratedFunction dtor in kvp.Value)
                {
                    // NOTE: args are 0 but the 'this' argument is implied (Usually in ecx. Decompilers shows it as the first argument)
                    if (dtor.NumArgs > 4)
                        continue;


                    if (_alreadyHookedDecorated.Contains(dtor.DecoratedName))
                    {
                        // Logger.Debug($"[WARNING] Attempted re-hooking of dtor. UnDecorated: {dtor.UndecoratedFullName} , Decorated: {dtor.DecoratedName}");
                        continue;
                    }
                    _alreadyHookedDecorated.Add(dtor.DecoratedName);


                    if (dtor.NumArgs > 1)
                    {
                        // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Skipping hooking DTOR {dtor.UndecoratedFullName} with {dtor.NumArgs} args");
                        continue;
                    }

                    DetoursNetWrapper.Instance.AddHook(type, dtor, UnifiedDtor, HarmonyPatchPosition.Prefix);
                    attemptedHookedCtorsCount++;
                    // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] DTOR hooked! {dtor.UndecoratedFullName} !~!~!~!~!~!~!");

                }
            }

            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking dtors. attempted to hook: {attemptedHookedCtorsCount} ctors");
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking dtors. DelegateStore.Mine.Count: {DelegateStore.Mine.Count}");
        }
        public static bool UnifiedDtor(object selfObj, object[] args, ref object retValue)
        {
            if (selfObj is NativeObject self)
            {
                DeregisterClass(self.Address, self.TypeInfo.ModuleName, self.TypeInfo.Name);

                // Intercept dtors here to prevent de-allocation
                if (_frozenObjectsToDtorUpdateActions.TryGetValue(self.Address, out var dtorUpdateAction))
                {
                    // Logger.Debug($"[UnifiedDtor] DING DING DING! Frozen object flow! Avoiding DTOR :) Address: 0x{self.Address:X16}");
                    dtorUpdateAction.Invoke(self.Address, self.TypeInfo);
                    return false; // Skip Original

                }
            }
            else
            {
                // Logger.Debug($"[UnifiedDtor] error Args: {args.Length}, Self: <ERROR!>");
            }
            return true; // Call Original
        }

        // AUTO CLASS INIT 2
        private void HookAutoClassInit2Funcs(Dictionary<TypeInfo, UndecoratedFunction> initMethods)
        {
            // Hook all __autoclassinit2
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Starting to hook __autoclassinit2. Count: {initMethods.Count}");
            foreach (var kvp in initMethods)
            {
                UndecoratedFunction autoClassInit2 = kvp.Value;
                // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Hooking {autoClassInit2.UndecoratedFullName}");
                DetoursNetWrapper.Instance.AddHook(kvp.Key, kvp.Value, UnifiedAutoClassInit2, HarmonyPatchPosition.Prefix);
            }

            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] Done hooking __autoclassinit2.");
            // Logger.Debug($"[{nameof(MsvcOffensiveGC)}] DelegateStore.Mine.Count: {DelegateStore.Mine.Count}");
        }

        private bool UnifiedAutoClassInit2(object selfObj, object[] args, ref object retvalue)
        {
            if (selfObj is NativeObject self)
            {
                // Logger.Debug($"[UnifiedAutoClassInit2] Secret: {self.TypeInfo.Name}, Args: {args.Length}");
                nuint size = (nuint)args.FirstOrDefault();
                // Logger.Debug($"[UnifiedAutoClassInit2] Secret: {self.TypeInfo.Name}, Args: {args.Length}, Self: 0x{size:x16}");
                lock (_classSizesLock)
                {
                    // Found a new match!
                    _classSizes[self.TypeInfo.FullTypeName] = size;
                }
            }

            else
            {
                // Logger.Debug($"[UnifiedAutoClassInit2] Args: {args.Length}, Self: <ERROR!>");
            }

            return true; // Don't skip original
        }


        // +-----------------+
        // | Object Tracking |
        // +-----------------+

        /// <summary>
        /// Indicate a specific class instance was allocated at a given address.
        /// </summary>
        public static void RegisterClass(nuint address, string moduleName, string className)
        {
            lock (_classToInstancesLock)
            {
                if (!_moduleToClasses.TryGetValue(moduleName, out var classToInstances))
                {
                    classToInstances = new NamedDict<HashSet<nuint>>();
                    _moduleToClasses[moduleName] = classToInstances;
                }
                if (!classToInstances.TryGetValue(className, out var instancesList))
                {
                    instancesList = new HashSet<nuint>();
                    classToInstances[className] = instancesList;
                }
                instancesList.Add(address);
            }
        }

        /// <summary>
        /// Indicate a specific class instance was destroyed at a given address.
        /// </summary>
        public static void DeregisterClass(nuint address, string moduleName, string className)
        {
            lock (_classToInstancesLock)
            {
                if (!_moduleToClasses.TryGetValue(moduleName, out var classToInstances))
                    return;
                if (!classToInstances.TryGetValue(className, out var instancesList))
                    return;
                instancesList.Remove(address);
            }
        }

        // +---------------------------+
        // | Class Sizes Match  Making |
        // +---------------------------+

        /// <summary>
        /// Indicate a specific size was allocated at a given address.
        /// </summary>
        public static void RegisterSize(nuint address, nuint size)
        {
            lock (_addressToSizeLock)
            {
                _addressToSize.AddOrUpdate(address, size);
                //// Logger.Debug($"[RegisterSize] Addr: 0x{address:x16}, Size: {size}");
            }
        }

        /// <summary>
        /// Given an address and the name of the class initalized there, check if a size was registered for that address.
        /// If so, record that match.
        /// </summary>
        public static void TryMatchClassToSize(nuint address, string fullTypeClassName)
        {
            // Check recent "allocations"
            bool res;
            nuint size;
            lock (_addressToSizeLock)
            {
                res = _addressToSize.Remove(address, out size);
            }
            // Logger.Debug($"[TryMatchClassToSize] fullTypeClassName: {fullTypeClassName}, Addr: 0x{address:x16}, Results: {res}");

            // Check if we already found the size of this class
            lock (_classSizesLock)
            {
                if (_classSizes.ContainsKey(fullTypeClassName))
                {
                    // Logger.Debug($"[TryMatchClassToSize] Already matched size of fullTypeClassName: {fullTypeClassName}");
                    return;
                }

                if (res)
                {
                    // Found a new match!
                    _classSizes[fullTypeClassName] = size;
                    // Logger.Debug($"[TryMatchClassToSize] Found size of class. Full Name: {fullTypeClassName}, Size: {size} bytes");
                }
            }
        }

        private static ConcurrentDictionary<ulong, Action<ulong, TypeInfo>> _frozenObjectsToDtorUpdateActions = new();

        // Pinning
        public void Pin(ulong objAddress, Action<ulong, TypeInfo> dtorUpdator)
        {
            // Set the DTORs registeration function aside so any dtor can register itself on-demand
            _frozenObjectsToDtorUpdateActions[objAddress] = dtorUpdator;

            // Ask the C++ Helper to watch for `free` calls to our address
            MsvcOffensiveGcHelper.AddAddress((IntPtr)objAddress);
        }

        // Unpinning
        public void Unpin(ulong objAddress)
        {
            _frozenObjectsToDtorUpdateActions.Remove(objAddress, out _);
            MsvcOffensiveGcHelper.RemoveAddress((IntPtr)objAddress);
            // TODO: Invoke dtors + free here?
        }
    }
}
