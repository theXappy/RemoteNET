using ScubaDiver.Rtti;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ScubaDiver
{
    internal class MsvcFrozenItemsCollection
    {

        private object _lock = new();
        private Dictionary<ulong, List<TypeInfo>> _frozenItemsToDestructors = new();
        /// <summary>How many times each object was pinned. It needs as many calls to <see cref="Unpin"/></summary>
        private Dictionary<ulong, int> _pinCounts = new();

        MsvcOffensiveGC _gc;
        MsvcTypesManager _typesManager;

        public MsvcFrozenItemsCollection(MsvcOffensiveGC gc, MsvcTypesManager typesManager)
        {
            _gc = gc ?? throw new ArgumentNullException(nameof(gc));
            _typesManager = typesManager ?? throw new ArgumentNullException(nameof(typesManager));
        }

        /// <summary>
        /// Pins an object of type <paramref name="type"/>: it survives its owner deleting it.
        /// </summary>
        public ulong Pin(ulong objAddress, TypeInfo type)
        {
            // Outside the lock: installing hooks must not wait on a target thread that is inside one of our
            // destructor hooks, waiting for this lock.
            ProtectFromDeletion(type);
            lock (_lock)
            {
                if (TryPinAgain(objAddress))
                    return objAddress;
                _frozenItemsToDestructors.Add(objAddress, new List<TypeInfo>());
                _pinCounts[objAddress] = 1;

                _gc.Pin(objAddress, RegisterDestructor);

                return objAddress;
            }
        }

        /// <summary>
        /// Makes sure pinned instances of <paramref name="type"/> survive their owner deleting them: `free` hooks
        /// in every module (including modules loaded since the diver started) and hooks on the type's destructors.
        /// </summary>
        private void ProtectFromDeletion(TypeInfo type)
        {
            List<UndecoratedModule> allModules = _typesManager.GetUndecoratedModules();
            _gc.HookFreeFuncsInAllModules(allModules);
            UndecoratedModule typeModule = allModules.FirstOrDefault(m => m.Name == type.ModuleName);
            if (typeModule != null)
                _gc.ProtectDtorsOf(typeModule, type);
        }

        /// <summary>Pins an object that is already pinned</summary>
        /// <returns>False if it isn't</returns>
        public bool TryPinAgain(ulong objAddress)
        {
            lock (_lock)
            {
                if (!_pinCounts.TryGetValue(objAddress, out int count))
                    return false;
                _pinCounts[objAddress] = count + 1;
                return true;
            }
        }

        /// <summary>
        /// Takes back one <see cref="Pin"/>. The object is no longer protected after the last one
        /// </summary>
        /// <returns>True if it was pinned, false if not.</returns>
        public bool Unpin(ulong objAddress)
        {
            lock (_lock)
            {
                if (!_pinCounts.TryGetValue(objAddress, out int count))
                    return false;
                if (count > 1)
                {
                    _pinCounts[objAddress] = count - 1;
                    return true;
                }
                _pinCounts.Remove(objAddress);
                _gc.Unpin(objAddress);
                if (!_frozenItemsToDestructors.Remove(objAddress, out var destructorsList))
                    return false;

                // TODO: run destructors
                foreach (var destructor in destructorsList)
                {
                    Logger.Debug($"[MsvcFrozenItemsCollection][WARNING] Trying to unpin object with pending destructor: {destructor} - NOT IMPLEMENTED!");
                }

                Logger.Debug($"[MsvcFrozenItemsCollection][INFO] Address 0x{objAddress:X16} removed from dict.");
                return true;
            }
        }

        public void UnpinAll()
        {
            lock (_lock)
            {
                foreach (ulong address in _pinCounts.Keys.ToList())
                {
                    _pinCounts[address] = 1;
                    Unpin(address);
                }
            }
        }

        private void RegisterDestructor(ulong objAddress, TypeInfo destructorType)
        {
            lock (_lock)
            {
                if (!_frozenItemsToDestructors.TryGetValue(objAddress, out List<TypeInfo> dtors))
                {
                    Logger.Debug($"[MsvcFrozenItemsCollection][WARNING] RegisterDestructor Invoked for address 0x{objAddress:X16} but it was not in the dict...");
                    return;
                }
                dtors.Add(destructorType);
            }
        }
    }
}
