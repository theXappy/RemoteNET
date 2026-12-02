# AOT Type Forge — PoC (step 1)

Scratch experiment for the idea discussed on the branch `aot-type-forge-poc`:
**can we forge .NET types at runtime *inside a Native AOT process*?**

Native AOT has no JIT, so you can't `Reflection.Emit` new types the normal way.
But virtual dispatch in AOT is a pure vtable read off the object's `MethodTable`
(EEType). That means we don't need the JIT to *redirect* behaviour — we can clone
a `MethodTable`, repoint a vtable slot, and AOT-compiled call sites will dispatch
straight into whatever we put there.

This folder is **step 1 only**: prove the vtable-forging mechanic in isolation,
with no second runtime involved yet.

## What it does

1. Makes a real `Animal` (one virtual method, `Sound()`) and a real `Dog` that
   overrides it.
2. Reads each object's `MethodTable` pointer (first field of the object).
3. **Finds `Sound()`'s vtable slot by diffing** the two MethodTables — the one
   slot that differs is the override. No hardcoded slot index.
4. Clones `Animal`'s `MethodTable` into native memory.
5. Repoints that one slot to our own `[UnmanagedCallersOnly]` function.
6. Allocates a GC object via `GetUninitializedObject(typeof(Animal))`, then swaps
   its `MethodTable` pointer to the forged one. Base size and GC layout are copied
   verbatim, so the AOT GC still sees a valid object.
7. Calls `Sound()` on an `Animal`-typed reference. If the forged slot is live, we
   get our sentinel (`0xF0F0`) back instead of `Animal`'s `0x0A01`.

Success looks like:

```
[forge]   >> ForgedSound invoked, this=0x...
[forge] forged.Sound() = 0xF0F0  (expect ForgedSentinel 0xF0F0)
[forge] SUCCESS: AOT virtual dispatch called into the forged slot.
```

## Run it

Native AOT only, on Windows (x64):

```
cd src/AotTypeForge.Poc
dotnet publish -r win-x64 -c Release
bin\Release\net8.0\win-x64\publish\AotTypeForge.Poc.exe
```

> A plain `dotnet run` on CoreCLR will compile but **won't behave correctly** —
> CoreCLR's `MethodTable` layout differs and it dispatches differently. The
> mechanic here is specific to the Native AOT object model.

## Deliberately out of scope here (next steps)

- **Two runtimes in one process.** Here the redirect target is compiled into the
  same AOT image, so there's no runtime boundary. Next step: point the slot at a
  stub that enters a hosted CoreCLR + RyuJIT, so the "new behaviour" is actually
  JIT-compiled managed code.
- **The GC-mode transition.** When AOT code calls the stub, the thread is still in
  cooperative mode for the AOT GC. The stub has to switch to preemptive (like a
  P/Invoke transition) before entering CoreCLR, and anything referenced across the
  boundary needs pinning / handle tracking.
- **New instance fields** (new GC layout), **interfaces**, **generics**, and
  **default interface methods** — each adds real work to the clone (interface map,
  dispatch map, GC series).

## Header layout caveat

`MethodTable` offsets are runtime-version sensitive by nature. The PoC leans on
this as little as it can: it reads `NumVtableSlots` live and finds the target slot
by diffing rather than trusting a fixed index. Still verify the header shape
against the runtime you target before building on it.
