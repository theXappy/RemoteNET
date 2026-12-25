using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ScubaDiver
{
    /// <summary>
    /// Gives objects of the target a number that stays the same when the garbage collector moves them.
    /// A handle doesn't keep its object alive, unless a client session holds it.
    /// </summary>
    internal sealed class HandleTable
    {
        private sealed class Entry
        {
            public long Id;
        }

        private sealed class Held
        {
            public object Object;
            public int Count;
        }

        private const int KeptCopies = 5000;

        private readonly object _lock = new();
        private readonly ConditionalWeakTable<object, Entry> _ids = new();
        private readonly Dictionary<long, WeakReference> _objects = new();
        private readonly Dictionary<string, Dictionary<long, Held>> _held = new();
        // A struct is described through a boxed copy that nobody else refers to. The latest ones are kept for a while,
        // so a client has time to look into them.
        private readonly Queue<object> _copies = new();
        private long _lastId;
        private int _nextCleanup = 10_000;

        public long HandleOf(object o)
        {
            lock (_lock)
            {
                if (_ids.TryGetValue(o, out Entry entry))
                    return entry.Id;

                entry = new Entry { Id = ++_lastId };
                _ids.Add(o, entry);
                _objects[entry.Id] = new WeakReference(o);
                if (o is ValueType)
                {
                    _copies.Enqueue(o);
                    if (_copies.Count > KeptCopies)
                        _copies.Dequeue();
                }
                if (_objects.Count > _nextCleanup)
                {
                    foreach (long dead in _objects.Where(kvp => !kvp.Value.IsAlive).Select(kvp => kvp.Key).ToList())
                        _objects.Remove(dead);
                    _nextCleanup = Math.Max(10_000, _objects.Count * 2);
                }
                return entry.Id;
            }
        }

        public object Get(long handle)
        {
            lock (_lock)
            {
                object o = _objects.TryGetValue(handle, out WeakReference reference) ? reference.Target : null;
                return o ?? throw new ObjectGoneException(handle);
            }
        }

        public void Hold(string session, object o)
        {
            long id = HandleOf(o);
            lock (_lock)
            {
                if (!_held.TryGetValue(session, out var held))
                    _held[session] = held = new Dictionary<long, Held>();
                if (!held.TryGetValue(id, out Held entry))
                    held[id] = entry = new Held { Object = o };
                entry.Count++;
            }
        }

        public void Release(string session, long handle)
        {
            lock (_lock)
            {
                if (_held.TryGetValue(session, out var held) && held.TryGetValue(handle, out Held entry) && --entry.Count <= 0)
                    held.Remove(handle);
            }
        }

        public void ReleaseAll(string session)
        {
            lock (_lock)
                _held.Remove(session);
        }
    }

    public sealed class ObjectGoneException : Exception
    {
        public ObjectGoneException(long handle) : base($"The object no longer exists (handle {handle})") { }
    }
}
