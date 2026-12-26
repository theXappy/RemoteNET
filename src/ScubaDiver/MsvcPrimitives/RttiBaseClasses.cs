using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScubaDiver.Rtti;

/// <summary>Reads the base classes of a class from the RTTI data its vftable refers to</summary>
public static unsafe class RttiBaseClasses
{
    public readonly record struct BaseClass(string Name, int Offset);

    private static readonly ConcurrentDictionary<nuint, IReadOnlyList<BaseClass>> _cache = new();

    /// <summary>All base classes, nearest first, with where they start in the object</summary>
    public static IReadOnlyList<BaseClass> Of(TypeInfo type) =>
        type is FirstClassTypeInfo firstClass ? _cache.GetOrAdd(firstClass.VftableAddress, Read) : Array.Empty<BaseClass>();

    private static IReadOnlyList<BaseClass> Read(nuint vftable)
    {
        // The compiler puts a pointer to the Complete Object Locator just before the vftable
        byte* locator = *(byte**)(vftable - (nuint)sizeof(nuint));
        bool relative = *(uint*)locator == 1; // x64: references are offsets from the module's base
        if (relative != (sizeof(nuint) == 8))
            return Array.Empty<BaseClass>();
        byte* moduleBase = relative ? locator - *(int*)(locator + 0x14) : null;
        byte* At(int reference) => relative ? moduleBase + reference : (byte*)(uint)reference;

        byte* hierarchy = At(*(int*)(locator + 0x10));
        int count = *(int*)(hierarchy + 8);
        int* descriptors = (int*)At(*(int*)(hierarchy + 0xC));
        if (count is < 1 or > 1000)
            return Array.Empty<BaseClass>();

        List<BaseClass> result = new();
        for (int i = 1; i < count; i++) // The first one is the class itself
        {
            byte* descriptor = At(descriptors[i]);
            string mangled = Marshal.PtrToStringAnsi((IntPtr)(At(*(int*)descriptor) + 2 * sizeof(nuint)));
            bool isVirtualBase = *(int*)(descriptor + 0xC) != -1;
            string name = RttiScanner.UnDecorateSymbolNameWrapper("?" + mangled.Substring(4)) /* without ".?AV" */;
            if (!string.IsNullOrEmpty(name) && !isVirtualBase && result.All(b => b.Name != name))
                result.Add(new BaseClass(name, *(int*)(descriptor + 8)));
        }
        return result;
    }
}
