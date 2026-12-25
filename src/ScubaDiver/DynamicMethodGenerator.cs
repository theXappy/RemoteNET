using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using DetoursNet;
using ScubaDiver.API;
using ScubaDiver.API.Hooking;
using ScubaDiver.Hooking;
using ScubaDiver.Rtti;
using TypeInfo = ScubaDiver.Rtti.TypeInfo;

namespace ScubaDiver;

public static class DetoursMethodGenerator
{
    public class DetouredFuncInfo
    {
        public TypeInfo DeclaringClass { get; set; }
        // Hooks are added and removed from the diver's threads while target threads run them:
        // change these lists only under `lock (list)`, and run hooks from a snapshot (see SnapshotOf).
        public List<HarmonyWrapper.HookCallback> PreHooks { get; set; }
        public List<HarmonyWrapper.HookCallback> PostHooks { get; set; }

        public static HarmonyWrapper.HookCallback[] SnapshotOf(List<HarmonyWrapper.HookCallback> hooks)
        {
            lock (hooks)
                return hooks.ToArray();
        }

        public UndecoratedFunction Target { get; set; }
        public MethodInfo GenerateMethodInfo { get; set; }
        public Delegate GeneratedDelegate { get; set; }
        public Type DelegateType { get; set; }
        public string Name { get; set; }
        public DetouredFuncInfo(
            TypeInfo declaringClass, UndecoratedFunction target,
            string name,
            MethodInfo generateMethodInfo, Delegate generatedDelegate, Type delegateType)
        {
            DeclaringClass = declaringClass;
            Target = target;
            GenerateMethodInfo = generateMethodInfo;
            GeneratedDelegate = generatedDelegate;
            DelegateType = delegateType;
            Name = name;
            PreHooks = new List<HarmonyWrapper.HookCallback>();
            PostHooks = new List<HarmonyWrapper.HookCallback>();
        }

        public T GetRealMethod<T>() where T : Delegate
        {
            // Ugly casting
            Delegate originalDelegate = DelegateStore.GetReal(GenerateMethodInfo);
            IntPtr functionPointer = Marshal.GetFunctionPointerForDelegate(originalDelegate);
            T output = (T)Marshal.GetDelegateForFunctionPointer(functionPointer, typeof(T));
            return output;
        }
    }

    private static Dictionary<string, DetouredFuncInfo> _trampolines = new();

    public delegate nuint DetoursWrapperCallback(DetouredFuncInfo tramp, object[] args);

    public static bool TryGetMethod(string generatedMethodName, out DetouredFuncInfo detouredFuncInfo)
    {
        return _trampolines.TryGetValue(generatedMethodName, out detouredFuncInfo);
    }

    public static void Remove(string generatedMethodName)
    {
        if (!TryGetMethod(generatedMethodName, out var detouredFuncInfo))
            return;

        if (detouredFuncInfo.PreHooks.Count > 0 || detouredFuncInfo.PostHooks.Count > 0)
            throw new Exception(
                $"DetouredFuncInfo to remove still had one or more hooks. Func Name: {detouredFuncInfo.Name} Class: {detouredFuncInfo.DeclaringClass}");

        _trampolines.Remove(generatedMethodName);
    }

    public static DetouredFuncInfo GetOrCreateMethod(TypeInfo targetType, UndecoratedFunction targetMethod, string generatedMethodName)
    {
        // Floating point return value are the only "special" cases because they 
        // aren't returned in rax, but in xmm0.
        Type retType = typeof(nuint);
        if (targetMethod.RetType == "float")
            retType = typeof(float);
        if (targetMethod.RetType == "double")
            retType = typeof(double);

        DetouredFuncInfo detouredFuncInfo;

        string key = $"{targetType.ModuleName}!{generatedMethodName}";
        if (!TryGetMethod(key, out detouredFuncInfo))
        {
            int floatsBitmap = NativeDelegatesFactory.GetFloatsBitmap(targetMethod.ArgTypes, p => p == "float" || p == "double");
            (var generatedMethodInfo, var generatedDelegate, var delType) = GenerateMethodForName(targetMethod.NumArgs.Value, floatsBitmap, retType, key);

            detouredFuncInfo = new DetouredFuncInfo(targetType, targetMethod, generatedMethodName, generatedMethodInfo,
                generatedDelegate, delType);

            _trampolines[key] = detouredFuncInfo;
        }

        return detouredFuncInfo;
    }



    private static (MethodInfo, Delegate, Type) GenerateMethodForName(int numArguments, int floatsBitmap, Type retType, string generatedMethodName)
    {
        // Create a dynamic method with the specified return type and parameter types
        Type[] parameters = GetParameterTypes(numArguments, floatsBitmap);
        DynamicMethod dynamicMethod = new DynamicMethod(generatedMethodName, retType, parameters);

        // Get the IL generator for the dynamic method
        ILGenerator il = dynamicMethod.GetILGenerator();

        // Load the generatedMethodName as a constant string
        //il.Emit(OpCodes.Ldstr, generatedMethodName);

        // Create an array to hold the arguments
        LocalBuilder argsLocal = il.DeclareLocal(typeof(object[]));
        il.Emit(OpCodes.Ldc_I4, numArguments); // Load the number of arguments
        il.Emit(OpCodes.Newarr, typeof(object)); // Create a new object array with the specified length
        il.Emit(OpCodes.Stloc, argsLocal); // Store it in the local variable

        // Load the arguments into the array
        for (int i = 0; i < numArguments; i++)
        {
            il.Emit(OpCodes.Ldloc, argsLocal); // Load the array
            il.Emit(OpCodes.Ldc_I4, i); // Load the index
            il.Emit(OpCodes.Ldarg, i); // Load the corresponding argument
            bool isFloating = i < 4 && parameters[i] == typeof(double);
            if (isFloating)
            {
                il.Emit(OpCodes.Box, typeof(double)); // Box the double argument
            }
            else
            {
                il.Emit(OpCodes.Box, typeof(nuint)); // Box the nuint argument
            }
            il.Emit(OpCodes.Stelem_Ref); // Store the argument in the array
        }

        // Call the Unified method
        il.Emit(OpCodes.Ldstr, generatedMethodName);
        il.Emit(OpCodes.Ldloc, argsLocal); // Load the array
        il.Emit(OpCodes.Call, typeof(DetoursMethodGenerator).GetMethod(nameof(Unified))); // Call the Unified method
        // Unified returns the raw bits. Functions that return a floating point value need them as one.
        if (retType == typeof(double))
        {
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.Int64BitsToDouble)));
        }
        else if (retType == typeof(float))
        {
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(nameof(BitConverter.Int32BitsToSingle)));
        }
        // Return the result from the dynamic method
        il.Emit(OpCodes.Ret);

        // Create a delegate from the dynamic method
        Type delType = NativeDelegatesFactory.GetDelegateType(retType, numArguments, floatsBitmap);
        Delegate del = dynamicMethod.CreateDelegate(delType);

        // Return the MethodInfo and the delegate
        return (dynamicMethod, del, delType);

        static Type[] GetParameterTypes(int numArguments, int floatsBitmap)
        {
            Type[] parameterTypes = new Type[numArguments];

            for (int i = 0; i < numArguments; i++)
            {
                parameterTypes[i] = typeof(nuint); // Parameters are of type long

                int floatFlag = 1 << i;
                if (i < 4 && (floatsBitmap & floatFlag) != 0)
                    parameterTypes[i] = typeof(double);
            }

            return parameterTypes;
        }
    }

    /// <summary>
    /// Unified patch entry point. Called by the Dynamic Method returned from <see cref="GenerateMethodForName"/>.
    /// </summary>
    /// <param name="generatedMethodName">The name of the generated Dynamic Method.</param>
    /// <param name="args">Native arguments provided to the hooked function</param>
    /// <returns>Result of the original function invocation, or return value if overriden by the prefix patch.</returns>
    public static nuint Unified(string generatedMethodName, params object[] args)
    {
        DetouredFuncInfo tramp = _trampolines[generatedMethodName];

        // First 4 args are ALWAYS double if floating point (so for both 'float' and 'double' parameters)
        // The rest of the args are ALWAYS nuint, for all types.
        object[] castedArgs = args.ToArray();
        for (int i = 0; i < castedArgs.Length; i++)
        {
            if (tramp.Target.ArgTypes[i] == "float")
            {
                if (castedArgs[i] is double floatingPointArg)
                {
                    castedArgs[i] = BitConverter.UInt32BitsToSingle((uint)(BitConverter.DoubleToUInt64Bits(floatingPointArg)));
                }
                else if (castedArgs[i] is nuint nuintArg)
                {
                    castedArgs[i] = BitConverter.UInt32BitsToSingle((uint)nuintArg);
                }
            }
            if (tramp.Target.ArgTypes[i] == "double")
            {
                if (castedArgs[i] is nuint nuintArg)
                {
                    castedArgs[i] = BitConverter.UInt64BitsToDouble(nuintArg);
                }
            }
        }

        // Call prefix hook
        object tempRetValue = 0;
        bool skipOriginal = RunPatchInPosition(HarmonyPatchPosition.Prefix, tramp, castedArgs, ref tempRetValue);
        if (!skipOriginal)
        {
            tempRetValue = 0;

            // Call original method
            Delegate realMethod = DelegateStore.Real[tramp.GenerateMethodInfo];
            tempRetValue = realMethod.DynamicInvoke(args);
        }

        // Call postfix hook
        RunPatchInPosition(HarmonyPatchPosition.Postfix, tramp, castedArgs, ref tempRetValue);

        return ToRegister(tempRetValue, tramp.Target.RetType);
    }

    /// <summary>
    /// The bits a native function has to leave in its return register for <paramref name="value"/>. Never throws, as
    /// an exception here would go into native code and end the target.
    /// </summary>
    private static nuint ToRegister(object value, string returnType)
    {
        try
        {
            if (returnType == "double")
                return (nuint)BitConverter.DoubleToUInt64Bits(value is nuint rawDouble ? BitConverter.UInt64BitsToDouble(rawDouble) : Convert.ToDouble(value));
            if (returnType == "float")
                return BitConverter.SingleToUInt32Bits(value is nuint rawFloat ? BitConverter.UInt32BitsToSingle((uint)rawFloat) : Convert.ToSingle(value));
        }
        catch (Exception ex)
        {
            Logger.Debug($"[DetoursMethodGenerator] Can't return {value} from a function that returns {returnType}: {ex.Message}");
            return 0;
        }
        return ToRegister(value);
    }

    private static nuint ToRegister(object tempRetValue)
    {
        nuint finalRetVal = 0;
        if (tempRetValue is nuint nuintVal2)
            finalRetVal = nuintVal2;
        else if (tempRetValue is nint nintVal2)
            finalRetVal = (nuint)nintVal2;
        else if (tempRetValue is int intVal2)
            finalRetVal = (nuint)intVal2;
        else if (tempRetValue is uint uintVal2)
            finalRetVal = (nuint)uintVal2;
        else if (tempRetValue is long longVal2)
            finalRetVal = (nuint)longVal2;
        else if (tempRetValue is ulong ulongVal2)
            finalRetVal = (nuint)ulongVal2;
        else if (tempRetValue is double doubleVal2)
            finalRetVal = (nuint)BitConverter.DoubleToUInt64Bits(doubleVal2);
        else if (tempRetValue is float floatVal2)
            finalRetVal = (nuint)BitConverter.SingleToUInt32Bits(floatVal2);

        else if (tempRetValue is bool boolVal)
            finalRetVal = boolVal ? (nuint)1 : 0;
        else if (tempRetValue is char charVal)
            finalRetVal = charVal;
        else if (tempRetValue is byte or sbyte or short or ushort)
            finalRetVal = (nuint)(nint)Convert.ToInt64(tempRetValue);

        return finalRetVal;
    }


    /// <returns>Boolean indicating 'skipOriginal'</returns>
    static bool RunPatchInPosition(HarmonyPatchPosition position, DetouredFuncInfo hookedFunc, object[] args, ref object retValue)
    {
        object self;
        int firstNonSelfArgIndex;
        if (hookedFunc.Target is UndecoratedExportedFunc uef && uef.IsStatic)
        {
            // Static method
            self = null;
            firstNonSelfArgIndex = 0;
        }
        else
        {
            // Instance method (probably)
            if (args.Length == 0)
                throw new Exception("Bad arguments to unmanaged HookCallback. Expecting at least 1 (for 'this').");

            self = new NativeObject((nuint)args.FirstOrDefault(), hookedFunc.DeclaringClass);
            firstNonSelfArgIndex = 1;
        }

        // Args without self
        object[] argsToForward = new object[args.Length - firstNonSelfArgIndex];
        for (int i = 0; i < argsToForward.Length; i++)
        {
            int argIndex = i + firstNonSelfArgIndex;
            object currentArg = args[argIndex];

            object valueToAssign;
            if (currentArg is nuint arg)
            {
                valueToAssign = ConvertNuintArg(hookedFunc, argIndex, arg);
            }
            else if (currentArg is double doubleArg)
            {
                valueToAssign = doubleArg;
            }
            else if (currentArg is float floatArg)
            {
                valueToAssign = floatArg;
            }
            else
            {
                throw new Exception($"Unexpected argument type from generated detour hook. Expected nuint or double, got: {args[i + 1].GetType().FullName}, Arg Num: {i}");
            }

            argsToForward[i] = valueToAssign;
        }


        bool skipOriginal = false;
        object newRetVal = retValue;
        bool retValModified = false;

        if (position == HarmonyPatchPosition.Prefix)
        {
            if (hookedFunc.PreHooks != null)
            {
                // Multi hooks is hard: Last one determines `skipOriginal` and ret val for all of them.
                foreach (HarmonyWrapper.HookCallback preHook in DetouredFuncInfo.SnapshotOf(hookedFunc.PreHooks))
                {
                    bool callOriginal = preHook.Invoke(self, argsToForward, ref newRetVal);
                    skipOriginal = !callOriginal;
                    retValModified = retValModified || skipOriginal;
                };
            }
        }
        else if (position == HarmonyPatchPosition.Postfix)
        {
            if (hookedFunc.PostHooks != null)
            {
                // Multi hooks is hard: Last one determines `skipOriginal` and ret val for all of them.
                foreach (HarmonyWrapper.HookCallback postHook in DetouredFuncInfo.SnapshotOf(hookedFunc.PostHooks))
                {
                    retValModified = postHook.Invoke(self, argsToForward, ref newRetVal);
                };
            }
        }
        else
        {
            throw new Exception($"Unexpected hook position fired. Pos: {position} , Method: {hookedFunc.Name}");
        }

        if (retValModified)
        {
            // ToRegister converts it to what the function returns
            retValue = newRetVal ?? (nuint)0;
        }

        return skipOriginal;

        static object ConvertNuintArg(DetouredFuncInfo hookedFunc, int argIndex, nuint arg)
        {
            object valueToAssign;
            string argType = hookedFunc.Target.ArgTypes[argIndex];
            if (argType == "char*" || argType == "char *")
            {
                if (arg != 0)
                {
                    // Only the address: a `char*` is often a binary buffer rather than a string, so reading it as a
                    // NUL-terminated string here would show garbage, or run into unmapped memory and kill the target.
                    // The client reads the bytes, or the string, when asked to.
                    valueToAssign = new CharStar(arg, null);
                }
                else
                {
                    valueToAssign = arg;
                }
            }
            else if (argType.EndsWith('*'))
            {
                // If the argument is a pointer, indicate it with a NativeObject
                // TODO: SecondClassTypeInfo is abused here
                string fixedArgType = argType[..^1].Trim();

                // split fixedArgType to namespace and name
                // Look for last index of "::" and split around it
                int lastIndexOfColonColon = fixedArgType.LastIndexOf("::");
                // take into consideration that "::" might no be present at all, and the namespace is empty
                string namespaceName = lastIndexOfColonColon == -1 ? "" : fixedArgType.Substring(0, lastIndexOfColonColon);
                string typeName = lastIndexOfColonColon == -1 ? fixedArgType : fixedArgType.Substring(lastIndexOfColonColon + 2);

                SecondClassTypeInfo typeInfo = new SecondClassTypeInfo(hookedFunc.DeclaringClass.ModuleName, namespaceName, typeName);
                valueToAssign = new NativeObject(arg, typeInfo);
            }
            else
            {
                // Primitive or struct or something else crazy
                valueToAssign = arg;
            }

            return valueToAssign;
        }
    }

}