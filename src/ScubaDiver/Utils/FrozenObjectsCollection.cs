using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ScubaDiver;

/// <summary>
/// Keeps objects at a fixed address, so the address can be used to refer to them.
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

    private readonly object _lock = new object();
    private readonly Dictionary<object, ulong> _addresses = new(new ReferenceComparer());
    private readonly Dictionary<ulong, GCHandle> _handles = new();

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
            if (_addresses.TryGetValue(o, out ulong address))
                return address;

            GCHandle handle = AllocPinned(o);
            address = GetAddress(o);
            _addresses[o] = address;
            _handles[address] = handle;
            return address;
        }
    }

    public bool TryGetPinnedObject(ulong addr, out object o)
    {
        lock (_lock)
        {
            bool found = _handles.TryGetValue(addr, out GCHandle handle);
            o = found ? handle.Target : null;
            return found;
        }
    }

    /// <summary>
    /// Unpins an object
    /// </summary>
    /// <returns>True if it was pinned, false if not.</returns>
    public bool Unpin(ulong objAddress)
    {
        lock (_lock)
        {
            if (!_handles.TryGetValue(objAddress, out GCHandle handle))
                return false;

            _addresses.Remove(handle.Target);
            _handles.Remove(objAddress);
            handle.Free();
            return true;
        }
    }

    public void UnpinAll()
    {
        lock (_lock)
        {
            foreach (GCHandle handle in _handles.Values)
                handle.Free();
            _handles.Clear();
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
