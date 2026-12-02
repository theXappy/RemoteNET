using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AotTypeForge.Poc
{
    // ---------------------------------------------------------------------
    // Step 1 of the "forge a type at runtime inside a Native AOT process"
    // experiment (branch: aot-type-forge-poc).
    //
    // Goal of THIS step, deliberately minimal:
    //   Prove that we can clone a Native AOT MethodTable, redirect a single
    //   virtual slot to code of our own, allocate an object that uses the
    //   forged MethodTable, and have AOT-compiled virtual dispatch call our
    //   code instead of the original method body.
    //
    // What this step intentionally does NOT do yet (future steps):
    //   - No second (CoreCLR) runtime / no GC-mode transitions. The redirect
    //     target here is an [UnmanagedCallersOnly] function compiled into the
    //     same AOT image, so there is no runtime boundary to cross. Once this
    //     works, the redirect target becomes a stub into a hosted CoreCLR +
    //     RyuJIT, with the preemptive/cooperative switch discussed.
    //   - No new instance fields (base size and GC layout are copied verbatim
    //     from the base type, so the AOT GC stays happy).
    //   - No interfaces / generics / default interface methods.
    //
    // Design note: we never hardcode "Sound() is vtable slot N". Instead we
    // diff the MethodTable of a real override (Dog) against the base (Animal);
    // the one slot that differs IS Sound()'s slot. That keeps the PoC robust
    // against layout/slot-ordering changes between runtime versions.
    // ---------------------------------------------------------------------

    internal static class Program
    {
        private static unsafe int Main()
        {
            Console.WriteLine("[forge] runtime: " + RuntimeInformation.FrameworkDescription);

            // Two real, AOT-compiled instances. Dog overrides Sound(); Animal does not.
            Animal animal = new Animal();
            Dog dog = new Dog();

            Console.WriteLine($"[forge] baseline Animal.Sound() = 0x{animal.Sound():X}  (expect 0x{Animal.AnimalSentinel:X})");
            Console.WriteLine($"[forge] baseline Dog.Sound()    = 0x{dog.Sound():X}  (expect 0x{Dog.DogSentinel:X})");

            MethodTable* animalMt = MethodTableOf(animal);
            MethodTable* dogMt = MethodTableOf(dog);

            Console.WriteLine($"[forge] Animal MT @ 0x{(nint)animalMt:X}  baseSize={animalMt->BaseSize}  vtableSlots={animalMt->NumVtableSlots}  interfaces={animalMt->NumInterfaces}");

            // 1) Find Sound()'s slot by diffing the two vtables.
            int slot = FindDifferingVtableSlot(animalMt, dogMt);
            if (slot < 0)
            {
                Console.WriteLine("[forge] FAILED: could not locate the overridden slot by diffing. Layout assumptions may be off for this runtime version.");
                return 2;
            }
            Console.WriteLine($"[forge] located Sound() at vtable slot {slot}");

            // 2) Clone Animal's MethodTable into native memory.
            MethodTable* forgedMt = CloneMethodTable(animalMt);
            Console.WriteLine($"[forge] cloned MT -> forged MT @ 0x{(nint)forgedMt:X}");

            // 3) Redirect that one slot to our own code.
            IntPtr originalSlot = forgedMt->GetVtableSlot(slot);
            forgedMt->SetVtableSlot(slot, (IntPtr)(delegate* unmanaged<IntPtr, int>)&ForgedSound);
            Console.WriteLine($"[forge] slot {slot}: 0x{(nint)originalSlot:X} -> 0x{(nint)(delegate* unmanaged<IntPtr, int>)&ForgedSound:X} (ForgedSound)");

            // 4) Allocate a real GC object, then swap its MethodTable to the forged one.
            //    GetUninitializedObject uses the AOT allocator, so the GC owns this object.
            //    The forged MT has identical base size + GC layout, so the GC stays valid.
            object raw = RuntimeHelpers.GetUninitializedObject(typeof(Animal));
            SetMethodTable(raw, forgedMt);
            Animal forged = (Animal)raw;

            // 5) The payoff: AOT-compiled virtual dispatch on an Animal-typed reference.
            //    If our forged slot is live, this returns our sentinel, not Animal's.
            int result = forged.Sound();
            Console.WriteLine($"[forge] forged.Sound() = 0x{result:X}  (expect ForgedSentinel 0x{ForgedSentinel:X})");

            bool ok = result == ForgedSentinel;
            Console.WriteLine(ok
                ? "[forge] SUCCESS: AOT virtual dispatch called into the forged slot."
                : "[forge] FAILURE: dispatch did not reach the forged slot.");
            return ok ? 0 : 1;
        }

        // Our redirected method body. [UnmanagedCallersOnly] so it has a plain
        // native entry point that can sit directly in a vtable slot. First arg
        // is the managed 'this' pointer that the virtual call site passes.
        private const int ForgedSentinel = 0xF0F0;

        [UnmanagedCallersOnly]
        private static int ForgedSound(IntPtr thisPtr)
        {
            Console.WriteLine($"[forge]   >> ForgedSound invoked, this=0x{(nint)thisPtr:X}");
            return ForgedSentinel;
        }

        // ---- raw MethodTable access --------------------------------------

        // The MethodTable pointer is the first pointer-sized field of every object.
        private static unsafe MethodTable* MethodTableOf(object o)
        {
            // Reinterpret the object reference as a pointer to its header.
            TypedReference tr = __makeref(o);
            IntPtr objAddr = **(IntPtr**)&tr;
            return *(MethodTable**)objAddr;
        }

        private static unsafe void SetMethodTable(object o, MethodTable* mt)
        {
            TypedReference tr = __makeref(o);
            IntPtr objAddr = **(IntPtr**)&tr;
            *(MethodTable**)objAddr = mt;
        }

        private static unsafe int FindDifferingVtableSlot(MethodTable* a, MethodTable* b)
        {
            int slots = Math.Min(a->NumVtableSlots, b->NumVtableSlots);
            int found = -1;
            for (int i = 0; i < slots; i++)
            {
                if (a->GetVtableSlot(i) != b->GetVtableSlot(i))
                {
                    if (found >= 0)
                    {
                        // More than one slot differs: ambiguous for this PoC. Keep
                        // the type hierarchy to exactly one override so this stays clean.
                        Console.WriteLine($"[forge]   note: multiple differing slots ({found}, {i}, ...)");
                    }
                    if (found < 0) found = i;
                }
            }
            return found;
        }

        private static unsafe MethodTable* CloneMethodTable(MethodTable* src)
        {
            // Copy the fixed header + all vtable slots. For this PoC the type has
            // no interfaces (NumInterfaces == 0), so the interface map that would
            // follow the vtable is empty and nothing past the vtable matters for
            // virtual dispatch. A fuller clone would also copy the interface map,
            // dispatch map and optional fields.
            int size = MethodTable.HeaderSize + src->NumVtableSlots * IntPtr.Size;
            IntPtr mem = Marshal.AllocHGlobal(size);
            Buffer.MemoryCopy(src, (void*)mem, size, size);
            return (MethodTable*)mem;
        }
    }

    // Base type with one virtual method. No fields, no interfaces: the simplest
    // thing that still exercises real vtable dispatch.
    public class Animal
    {
        public const int AnimalSentinel = 0x0A01;
        public virtual int Sound() => AnimalSentinel;
    }

    // A real override. Its only purpose is to give us a second MethodTable whose
    // Sound() slot differs from Animal's, so we can locate the slot by diffing.
    public class Dog : Animal
    {
        public const int DogSentinel = 0x0D09;
        public override int Sound() => DogSentinel;
    }

    // Native AOT MethodTable (a.k.a. EEType) header, x64 layout.
    //
    //   offset  size  field
    //   0       4     flags (low 16 bits = component size for arrays/strings)
    //   4       4     base size
    //   8       8     related type (base type pointer, for a regular class)
    //   16      2     number of vtable slots
    //   18      2     number of interfaces
    //   20      4     hash code
    //   24      ...   vtable slots (void* each), then interface map, etc.
    //
    // These offsets are runtime-version sensitive by nature (the whole project
    // is), which is why the PoC reads NumVtableSlots live and locates the target
    // slot by diffing rather than trusting a hardcoded index. Verify the header
    // shape against the target runtime before relying on it.
    [StructLayout(LayoutKind.Explicit)]
    internal unsafe struct MethodTable
    {
        public const int HeaderSize = 24;

        [FieldOffset(0)] public uint Flags;
        [FieldOffset(4)] public uint BaseSize;
        [FieldOffset(8)] public MethodTable* RelatedType;
        [FieldOffset(16)] public ushort NumVtableSlots;
        [FieldOffset(18)] public ushort NumInterfaces;
        [FieldOffset(20)] public uint HashCode;

        public IntPtr GetVtableSlot(int index)
        {
            fixed (MethodTable* self = &this)
            {
                IntPtr* vtable = (IntPtr*)((byte*)self + HeaderSize);
                return vtable[index];
            }
        }

        public void SetVtableSlot(int index, IntPtr value)
        {
            fixed (MethodTable* self = &this)
            {
                IntPtr* vtable = (IntPtr*)((byte*)self + HeaderSize);
                vtable[index] = value;
            }
        }
    }
}
