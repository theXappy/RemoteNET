using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ScubaDiver;

/// <summary>
/// Keeps objects at a fixed address, so the address can be used to refer to them. An object can be pinned several
/// times, and then needs as many calls to <see cref="Unpin"/>.
/// </summary>
public class FrozenObjectsCollection
{
    /// <summary>
    /// Objects are told apart by reference. Using their own Equals and GetHashCode would run the target's code, and
    /// mix up different objects that are equal to each other.
    /// </summary>
    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        int IEqualityComparer<object>.GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    // GCHandle.Alloc refuses to pin objects that contain references. The runtime itself has no problem with them, and
    // this private method puts an object in an existing handle without checking.
    private static readonly MethodInfo _setHandleTarget =
        typeof(GCHandle).GetMethod("InternalSet", BindingFlags.Static | BindingFlags.NonPublic);

    private sealed class Pinned
    {
        public GCHandle Handle;
        public int Count;
    }

    private readonly object _lock = new object();
    private readonly Dictionary<object, ulong> _addresses = new(new ReferenceComparer());
    private readonly Dictionary<ulong, Pinned> _pinned = new();

    /// <summary>
    /// Return the address where an object is pinned. If the object isn't pinned, false is returned.
    /// </summary>
    /// <returns>True if it was pinned, False if it wasn't</returns>
    public bool TryGetPinningAddress(object o, out ulong addr)
    {
        lock (_lock)
            return _addresses.TryGetValue(o, out addr);
    }

    public ulong Pin(object o)
    {
        lock (_lock)
        {
            if (!_addresses.TryGetValue(o, out ulong address))
            {
                GCHandle handle = AllocPinned(o);
                address = GetAddress(o);
                _addresses[o] = address;
                _pinned[address] = new Pinned { Handle = handle };
            }
            _pinned[address].Count++;
            return address;
        }
    }

    public bool TryGetPinnedObject(ulong addr, out object o)
    {
        lock (_lock)
        {
            bool found = _pinned.TryGetValue(addr, out Pinned pinned);
            o = found ? pinned.Handle.Target : null;
            return found;
        }
    }

    /// <summary>
    /// Takes back one <see cref="Pin"/>. The object can move and be collected after the last one
    /// </summary>
    /// <returns>True if it was pinned, false if not.</returns>
    public bool Unpin(ulong objAddress)
    {
        lock (_lock)
        {
            if (!_pinned.TryGetValue(objAddress, out Pinned pinned))
                return false;
            if (--pinned.Count > 0)
                return true;

            _addresses.Remove(pinned.Handle.Target);
            _pinned.Remove(objAddress);
            pinned.Handle.Free();
            return true;
        }
    }

    public void UnpinAll()
    {
        lock (_lock)
        {
            foreach (Pinned pinned in _pinned.Values)
                pinned.Handle.Free();
            _pinned.Clear();
            _addresses.Clear();
        }
    }

    private static GCHandle AllocPinned(object o)
    {
        if (_setHandleTarget == null)
            throw new NotSupportedException("Can't pin objects: this .NET version has no GCHandle.InternalSet");

        GCHandle handle = GCHandle.Alloc(null, GCHandleType.Pinned);
        // The lowest bit only marks the handle as a pinned one
        IntPtr rawHandle = (IntPtr)((long)GCHandle.ToIntPtr(handle) & ~1L);
        // .NET Framework has a third parameter: whether to check the object like GCHandle.Alloc does
        object[] args = _setHandleTarget.GetParameters().Length == 3
            ? new object[] { rawHandle, o, false }
            : new object[] { rawHandle, o };
        try
        {
            _setHandleTarget.Invoke(null, args);
        }
        catch
        {
            handle.Free();
            throw;
        }
        return handle;
    }

    /// <summary>The object's address. Only meaningful while the object is pinned.</summary>
    private static unsafe ulong GetAddress(object o) => (ulong)*(UIntPtr*)Unsafe.AsPointer(ref o);
}
