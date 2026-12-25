using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ScubaDiver;

/// <summary>
/// Keeps objects at a fixed address. Objects are pinned in small groups, so pinning or releasing one doesn't touch
/// all the others.
/// </summary>
public class FrozenObjectsCollection
{
    private const int GroupSize = 32;

    /// <summary>
    /// Objects are told apart by reference. Using their own Equals and GetHashCode would run the target's code, and
    /// mix up different objects that are equal to each other.
    /// </summary>
    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        int IEqualityComparer<object>.GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private sealed class Group
    {
        public object[] Objects = new object[0];
        public ulong[] Addresses = new ulong[0];
        private Task _freezer;
        private ManualResetEvent _unfreeze;

        /// <summary>
        /// Replaces the group's objects. The new ones are pinned before the old ones are let go, so objects that stay
        /// in the group don't move.
        /// </summary>
        public void Set(object[] objects)
        {
            Task newFreezer = null;
            ManualResetEvent newUnfreeze = null;
            ulong[] addresses = new ulong[objects.Length];
            if (objects.Length > 0)
            {
                var func = FreezeFuncsFactory.Generate(objects.Length);
                newUnfreeze = new ManualResetEvent(false);
                using ManualResetEvent frozen = new ManualResetEvent(false);
                // The freezer waits for as long as the objects are pinned: don't take a thread pool thread for that
                newFreezer = Task.Factory.StartNew(() => func(objects, addresses, frozen, newUnfreeze),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                frozen.WaitOne();
            }

            _unfreeze?.Set();
            _freezer?.Wait();
            _unfreeze?.Dispose();

            _freezer = newFreezer;
            _unfreeze = newUnfreeze;
            Objects = objects;
            Addresses = addresses;
        }
    }

    private readonly object _lock = new object();
    private readonly List<Group> _groups = new List<Group>();
    private readonly Dictionary<object, (Group Group, ulong Address)> _byObject = new(new ReferenceComparer());
    private readonly Dictionary<ulong, object> _byAddress = new();

    /// <summary>
    /// Return the address where an object is pinned. If the object isn't pinned, false is returned.
    /// </summary>
    /// <returns>True if it was pinned, False if it wasn't</returns>
    public bool TryGetPinningAddress(object o, out ulong addr)
    {
        lock (_lock)
        {
            bool found = _byObject.TryGetValue(o, out var entry);
            addr = entry.Address;
            return found;
        }
    }

    public ulong Pin(object o)
    {
        lock (_lock)
        {
            if (_byObject.TryGetValue(o, out var entry))
                return entry.Address;

            Group group = _groups.FirstOrDefault(g => g.Objects.Length < GroupSize);
            if (group == null)
            {
                group = new Group();
                _groups.Add(group);
            }

            group.Set(group.Objects.Concat(new[] { o }).ToArray());
            ulong address = group.Addresses[group.Addresses.Length - 1];
            _byObject[o] = (group, address);
            _byAddress[address] = o;
            return address;
        }
    }

    public bool TryGetPinnedObject(ulong addr, out object o)
    {
        lock (_lock)
            return _byAddress.TryGetValue(addr, out o);
    }

    /// <summary>
    /// Unpins an object
    /// </summary>
    /// <returns>True if it was pinned, false if not.</returns>
    public bool Unpin(ulong objAddress)
    {
        lock (_lock)
        {
            if (!_byAddress.TryGetValue(objAddress, out object o))
                return false;

            Group group = _byObject[o].Group;
            _byObject.Remove(o);
            _byAddress.Remove(objAddress);
            group.Set(group.Objects.Where(other => !ReferenceEquals(other, o)).ToArray());
            if (group.Objects.Length == 0)
                _groups.Remove(group);
            return true;
        }
    }

    public void UnpinAll()
    {
        lock (_lock)
        {
            foreach (Group group in _groups)
                group.Set(new object[0]);
            _groups.Clear();
            _byObject.Clear();
            _byAddress.Clear();
        }
    }
}
