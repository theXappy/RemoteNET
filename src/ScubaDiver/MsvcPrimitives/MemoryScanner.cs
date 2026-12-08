using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.System.Memory;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ScubaDiver.Rtti;

namespace ScubaDiver
{
    public unsafe class MemoryScanner : IDisposable
    {
        public HANDLE _processHandle;
        private bool _is32Bit;
        private readonly ManagedHeapRanges _managedHeapRanges;

        public MemoryScanner()
        {
            Process process = Process.GetCurrentProcess();
            _processHandle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_ALL_ACCESS, true, (uint)process.Id);
            if (_processHandle.IsNull) throw new TricksterException();

            BOOL is32Bit;
            PInvoke.IsWow64Process(_processHandle, &is32Bit);
            _is32Bit = is32Bit;

            // Created here rather than at the first scan: it learns about GC heap segments from runtime events,
            // so it has to be listening before the GC creates them.
            _managedHeapRanges = new ManagedHeapRanges();
        }

        public void Dispose()
        {
            // Unsubscribes from the runtime's GC events. The diver's runtime stays loaded in the target after the
            // diver exits, so the listener would otherwise keep running for the life of the process.
            _managedHeapRanges.Dispose();
        }

        private MemoryRegionInfo[] ScanRegionInfoCore()
        {
            ulong stop = _is32Bit ? uint.MaxValue : 0x7ffffffffffffffful;
            nuint size = (nuint)sizeof(MEMORY_BASIC_INFORMATION);

            List<MemoryRegionInfo> list = new();

            MEMORY_BASIC_INFORMATION mbi;
            nuint address = 0;


            while (address < stop && PInvoke.VirtualQueryEx(_processHandle, (void*)address, &mbi, size) > 0 && address + mbi.RegionSize > address)
            {
                if (mbi.State == VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT &&
                    !mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_NOACCESS) &&
                    !mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_GUARD) &&
                    !mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_NOCACHE))
                    list.Add(new MemoryRegionInfo(mbi.BaseAddress, mbi.RegionSize));
                address += mbi.RegionSize;
            }

            return list.ToArray();
        }

        public IDictionary<ulong, IReadOnlyCollection<ulong>> ScanRegions(IEnumerable<nuint> xoredVftables, nuint xorMask)
        {
            // Get regions
            MemoryRegionInfo[] scannedRegions = ScanRegionInfoCore();

            // Scan regions
            IDictionary<ulong, IReadOnlyCollection<ulong>> res = ScanRegionsCore2(scannedRegions, xoredVftables, xorMask);
            return res;
        }

        //
        // The scan runs inside the target, so it must never write a raw vftable address anywhere: any such copy would
        // be found by the scan itself and reported as an object that doesn't exist.
        //  * Vftables are passed to the native kernel only masked (vftable ^ key, with a fresh random key per scan).
        //  * The kernel (ScanKernel_*.asm in MsvcOffensiveGcHelper) reads memory in place and masks each slot straight
        //    from memory, then compares masked values, so a raw vftable never appears in a register or in memory.
        //  * The diver's own .NET heap is skipped: native objects never live there, but the diver's managed objects
        //    can hold vftable addresses (e.g. parsed export tables).
        //  * Each hit is re-checked after the scan, to drop objects freed while the scan was running.
        //

        /// <summary>
        /// Input and output of one native scan call. The layout is shared with SCAN_STATE in InPlaceScan.cpp and with
        /// the field offsets in ScanKernel_*.asm; keep all three in sync.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct ScanState
        {
            /// <summary>Address of the next slot to scan. The kernel advances it and writes it back on return.</summary>
            public nuint CurrentAddress;
            /// <summary>End (exclusive) of the range to scan.</summary>
            public nuint EndAddress;
            /// <summary>The masked vftables, as a hash set (see <see cref="MaskedVftableSet"/>).</summary>
            public nuint HashTable;
            /// <summary>Hash table size minus one (the size is a power of two).</summary>
            public nuint HashTableMask;
            /// <summary>This scan's random key. Table entries hold vftable ^ key.</summary>
            public nuint MaskKey;
            /// <summary>Where the kernel writes the next hit record ({ slot address, hash table index }).</summary>
            public nuint NextHitRecord;
            /// <summary>End of the hit record buffer. The kernel returns early when it is full.</summary>
            public nuint HitRecordsEnd;
            /// <summary>
            /// Quick rejection test used by the AVX2 kernel (x64 only; 0 disables it). Checking the hash table for
            /// every slot is the slow part of the scan, and almost no memory holds a vftable. All the vftables we look
            /// for share many bits (they sit in a few DLL address ranges, so their high bits match, and they are
            /// 8-aligned). XOR with the key keeps bit positions, so all masked vftables share the same bits too.
            /// PrefilterMask selects those bits and PrefilterValue is their common value: a slot whose masked
            /// value differs on them cannot be one of the vftables, and is skipped without a hash table lookup.
            /// </summary>
            public nuint PrefilterMask;
            /// <summary>See <see cref="PrefilterMask"/>.</summary>
            public nuint PrefilterValue;
        }

        [DllImport("MsvcOffensiveGcHelper.dll", EntryPoint = "ScanInPlace", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ScanInPlace(ScanState* state);

        private const int HitBufferRecords = 256;

        /// <summary>
        /// The vftables of one scan, masked with a fresh random key, in a native hash set that the scan kernel reads.
        ///
        /// Hash set layout: an array of pointer-sized entries whose size is a power of two, at most a quarter full.
        /// Each entry is a masked vftable (vftable ^ key), or 0 for an empty entry. A masked value is stored at index
        /// (maskedValue >> alignmentBits) & HashTableMask, or at the next free index after it (linear probing).
        /// alignmentBits (3 on x64, 2 on x86) drops the low bits, which are the same for every vftable because
        /// vftables are pointer-aligned. The assembly kernels compute the same index to look a value up, so any
        /// change to this layout must be made in ScanKernel_*.asm too.
        /// </summary>
        private sealed class MaskedVftableSet : IDisposable
        {
            public nuint* HashTable;
            public nuint HashTableMask;
            public nuint MaskKey;
            public nuint PrefilterMask;
            public nuint PrefilterValue;
            /// <summary>For each hash table index, the caller's xored vftable stored there.</summary>
            public nuint[] XoredVftableByIndex;

            public MaskedVftableSet(IReadOnlyCollection<nuint> xoredVftables, nuint xorMask, bool is32Bit)
            {
                int size = 16;
                while (size < xoredVftables.Count * 4)
                    size *= 2;
                HashTableMask = (nuint)(size - 1);
                int alignmentBits = is32Bit ? 2 : 3;
                HashTable = (nuint*)NativeMemory.AllocZeroed((nuint)size, (nuint)sizeof(nuint));
                XoredVftableByIndex = new nuint[size];
                while (true)
                {
                    MaskKey = NewKey(is32Bit);
                    // xored ^ (xorMask ^ key) == vftable ^ key: the raw vftable is never computed.
                    nuint remask = xorMask ^ MaskKey;
                    bool ok = true;
                    foreach (nuint xored in xoredVftables)
                    {
                        nuint masked = xored ^ remask;
                        if (masked == 0) { ok = false; break; } // 0 marks empty entries; pick another key
                        nuint index = (masked >> alignmentBits) & HashTableMask;
                        while (HashTable[index] != 0 && HashTable[index] != masked)
                            index = (index + 1) & HashTableMask;
                        HashTable[index] = masked;
                        XoredVftableByIndex[index] = xored;
                    }
                    if (ok)
                        break;
                    new Span<nuint>(HashTable, size).Clear();
                    Array.Clear(XoredVftableByIndex);
                }

                // The AVX2 kernel's quick rejection test (see ScanState.PrefilterMask): the bits on which all masked
                // vftables agree, and their common value. Computed from the masked values only.
                if (!is32Bit)
                {
                    nuint first = 0, agreeingBits = ~(nuint)0;
                    bool any = false;
                    for (int i = 0; i < size; i++)
                    {
                        if (HashTable[i] == 0) continue;
                        if (!any) { first = HashTable[i]; any = true; }
                        agreeingBits &= ~(HashTable[i] ^ first);
                    }
                    PrefilterMask = any ? agreeingBits : 0;
                    PrefilterValue = first & PrefilterMask;
                }
            }

            private static nuint NewKey(bool is32Bit)
            {
                ulong key = 0;
                while (key == 0)
                    key = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
                return is32Bit ? (nuint)(uint)(key | 1) : (nuint)key;
            }

            /// <summary>Scans [start, end) in place, reporting each hit as (address, xored vftable).</summary>
            public void Scan(nuint start, nuint end, Action<ulong, nuint> onHit)
            {
                nuint* hitRecords = stackalloc nuint[HitBufferRecords * 2];
                ScanState state = new()
                {
                    CurrentAddress = start, EndAddress = end,
                    HashTable = (nuint)HashTable, HashTableMask = HashTableMask, MaskKey = MaskKey,
                    NextHitRecord = (nuint)hitRecords, HitRecordsEnd = (nuint)(hitRecords + HitBufferRecords * 2),
                    PrefilterMask = PrefilterMask, PrefilterValue = PrefilterValue,
                };
                while (true)
                {
                    int result = ScanInPlace(&state);
                    for (nuint* record = hitRecords; record < (nuint*)state.NextHitRecord; record += 2)
                        onHit(record[0], XoredVftableByIndex[(int)record[1]]);
                    state.NextHitRecord = (nuint)hitRecords;
                    if (result != 1) // 1: the hit record buffer was full, continue from CurrentAddress
                        break;
                }
            }

            public void Dispose()
            {
                if (HashTable != null)
                {
                    NativeMemory.Free(HashTable);
                    HashTable = null;
                }
            }
        }

        private sealed class RangeSet
        {
            private readonly List<(ulong Start, ulong End)> _ranges = new();

            public RangeSet(IEnumerable<(ulong Start, ulong End)> ranges)
            {
                foreach (var r in ranges.Where(r => r.End > r.Start).OrderBy(r => r.Start))
                {
                    if (_ranges.Count > 0 && r.Start <= _ranges[^1].End)
                        _ranges[^1] = (_ranges[^1].Start, Math.Max(_ranges[^1].End, r.End));
                    else
                        _ranges.Add(r);
                }
            }

            public bool Contains(ulong address)
            {
                int lo = 0, hi = _ranges.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    if (address < _ranges[mid].Start) hi = mid - 1;
                    else if (address >= _ranges[mid].End) lo = mid + 1;
                    else return true;
                }
                return false;
            }
        }

        /// <summary>The part of [start, start+size) that is still committed, readable and not a guard page.</summary>
        private nuint ReadableEnd(nuint start, nuint size)
        {
            MEMORY_BASIC_INFORMATION mbi;
            if (PInvoke.VirtualQueryEx(_processHandle, (void*)start, &mbi, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0 ||
                mbi.State != VIRTUAL_ALLOCATION_TYPE.MEM_COMMIT ||
                mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_NOACCESS) ||
                mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_GUARD) ||
                mbi.Protect.HasFlag(PAGE_PROTECTION_FLAGS.PAGE_NOCACHE))
                return start;
            nuint regionEnd = (nuint)mbi.BaseAddress + mbi.RegionSize;
            return Math.Min(regionEnd, start + size);
        }

        private IDictionary<ulong, IReadOnlyCollection<ulong>> ScanRegionsCore2(MemoryRegionInfo[] regionInfoArray, IEnumerable<nuint> xoredVftables, nuint xorMask)
        {
            List<nuint> xoredList = xoredVftables.Distinct().ToList();
            ConcurrentDictionary<ulong, ConcurrentBag<ulong>> results = new();
            foreach (nuint xoredVftable in xoredList)
                results[(ulong)xoredVftable] = new ConcurrentBag<ulong>();
            if (xoredList.Count == 0)
                return new Dictionary<ulong, IReadOnlyCollection<ulong>>();

            _managedHeapRanges.Probe();
            RangeSet managedHeap = new(_managedHeapRanges.Ranges);
            nuint slotSize = _is32Bit ? 4u : 8u;

            using MaskedVftableSet set = new(xoredList, xorMask, _is32Bit);
            Parallel.For(0, regionInfoArray.Length, i =>
            {
                nuint start = (nuint)regionInfoArray[i].BaseAddress;
                // Regions never straddle reservations, so a region starting in a GC segment is entirely GC memory.
                if (managedHeap.Contains(start))
                    return;
                nuint end = ReadableEnd(start, regionInfoArray[i].Size);
                set.Scan(start, end, (address, xored) => results[(ulong)xored].Add(address));
            });

            // Re-check every hit with the kernel: objects freed or overwritten during the scan no longer match.
            managedHeap = new(_managedHeapRanges.Ranges); // include segments created during the scan
            int inManagedHeap = 0, stale = 0;
            Dictionary<ulong, IReadOnlyCollection<ulong>> filtered = new();
            foreach (var kvp in results)
            {
                List<ulong> kept = new();
                foreach (ulong address in kvp.Value.Distinct())
                {
                    if (managedHeap.Contains(address)) { inManagedHeap++; continue; }
                    bool holds = false;
                    set.Scan((nuint)address, (nuint)address + slotSize, (_, xored) => holds |= (ulong)xored == kvp.Key);
                    if (holds) kept.Add(address);
                    else stale++;
                }
                filtered[kvp.Key] = kept;
            }
            if (inManagedHeap + stale > 0)
                Logger.Debug($"[MemoryScanner] Dropped hits: {inManagedHeap} in the diver's .NET heap, {stale} no longer holding the vftable");
            return filtered;
        }

        /// <summary>
        /// Scan the process memory for vftables to spot instances of First-Class types.
        /// </summary>
        /// <param name="memScanner"></param>
        /// <param name="typeInfos"></param>
        /// <returns></returns>
        public Dictionary<FirstClassTypeInfo, IReadOnlyCollection<ulong>> Scan(IEnumerable<FirstClassTypeInfo> typeInfos)
        {
            Dictionary<nuint, FirstClassTypeInfo> xoredVftableToType = new();
            foreach (FirstClassTypeInfo typeInfo in typeInfos)
            {
                if (xoredVftableToType.ContainsKey(typeInfo.XoredVftableAddress))
                    continue;

                xoredVftableToType[typeInfo.XoredVftableAddress] = typeInfo;
            }

            // Maps xored vftables to instances
            IDictionary<ulong, IReadOnlyCollection<ulong>> xoredVftablesToInstances =
                    ScanRegions(xoredVftableToType.Keys, FirstClassTypeInfo.XorMask);

            Dictionary<FirstClassTypeInfo, IReadOnlyCollection<ulong>> res = new();
            foreach (var kvp in xoredVftablesToInstances)
            {
                res[xoredVftableToType[(nuint)kvp.Key]] = kvp.Value;
            }

            return res;
        }
    }

    /// <summary>
    /// Address ranges of this process's own .NET GC heap (the diver's runtime). Native C++ objects never live
    /// there, but the diver's managed objects can hold raw vftable pointers (e.g. export tables it parsed), live or
    /// as garbage waiting for a collection, so the instance scan must skip these ranges.
    /// Segments that exist when tracking starts are found by probing objects in each heap (SOH, LOH, POH); segments
    /// the GC creates or frees later are tracked through the runtime's own GC events.
    /// Owned by <see cref="MemoryScanner"/>, which disposes it (disposing an EventListener unsubscribes it).
    /// </summary>
    internal sealed unsafe class ManagedHeapRanges : System.Diagnostics.Tracing.EventListener
    {
        private const string RuntimeEventSource = "Microsoft-Windows-DotNETRuntime";
        private const System.Diagnostics.Tracing.EventKeywords GcKeyword = (System.Diagnostics.Tracing.EventKeywords)0x1;

        // Allocation (reservation) base -> end, for every segment reservation seen.
        private readonly ConcurrentDictionary<ulong, ulong> _reservations = new();

        public ManagedHeapRanges()
        {
            Probe();
        }

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource eventSource)
        {
            if (eventSource.Name == RuntimeEventSource)
                EnableEvents(eventSource, System.Diagnostics.Tracing.EventLevel.Informational, GcKeyword);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            try
            {
                if (e.EventName == null || e.Payload == null || e.PayloadNames == null)
                    return;
                int addressIndex = e.PayloadNames.IndexOf("Address");
                if (addressIndex < 0)
                    return;
                ulong address = Convert.ToUInt64(e.Payload[addressIndex]);
                if (e.EventName.StartsWith("GCCreateSegment"))
                    AddReservationOf(address);
                else if (e.EventName.StartsWith("GCFreeSegment"))
                {
                    // The memory may already be released, so match by range rather than re-querying it.
                    foreach (var kvp in _reservations)
                        if (kvp.Key <= address && address < kvp.Value)
                            _reservations.TryRemove(kvp.Key, out _);
                }
            }
            catch
            {
                // Never let a diagnostics callback throw into the runtime.
            }
        }

        /// <summary>Finds the segments currently used for small, large and pinned objects.</summary>
        public void Probe()
        {
            AddReservationOf(new byte[16]);                              // SOH (ephemeral segment)
            AddReservationOf(new byte[128 * 1024]);                      // LOH
            AddReservationOf(GC.AllocateArray<byte>(16, pinned: true));  // POH
        }

        private void AddReservationOf(object obj)
        {
            GCHandle handle = GCHandle.Alloc(obj, GCHandleType.Pinned);
            try
            {
                AddReservationOf((ulong)handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        private void AddReservationOf(ulong address)
        {
            (ulong reservationBase, ulong reservationEnd) = ReservationOf(address);
            if (reservationBase != 0)
                _reservations[reservationBase] = reservationEnd;
        }

        /// <summary>The whole reservation (allocation) that contains <paramref name="address"/>.</summary>
        private static (ulong Base, ulong End) ReservationOf(ulong address)
        {
            HANDLE self = new HANDLE((IntPtr)(-1)); // current-process pseudo handle
            nuint size = (nuint)sizeof(MEMORY_BASIC_INFORMATION);
            MEMORY_BASIC_INFORMATION mbi;
            if (PInvoke.VirtualQueryEx(self, (void*)address, &mbi, size) == 0 || mbi.State == VIRTUAL_ALLOCATION_TYPE.MEM_FREE)
                return (0, 0);
            ulong reservationBase = (ulong)mbi.AllocationBase;
            ulong end = reservationBase;
            while (PInvoke.VirtualQueryEx(self, (void*)end, &mbi, size) != 0 && (ulong)mbi.AllocationBase == reservationBase)
                end = (ulong)mbi.BaseAddress + (ulong)mbi.RegionSize;
            return (reservationBase, end);
        }

        public IEnumerable<(ulong Start, ulong End)> Ranges => _reservations.Select(kvp => (kvp.Key, kvp.Value));
    }

    public unsafe struct MemoryRegionInfo
    {
        public void* BaseAddress;
        public nuint Size;
        public MemoryRegionInfo(void* baseAddress, nuint size) { BaseAddress = baseAddress; Size = size; }
    }

    public unsafe struct MemoryRegion
    {
        public void* Pointer { get; set; }
        public void* BaseAddress { get; set; }
        public nuint Size { get; set; }
        public MemoryRegion(void* pointer, void* baseAddress, nuint size) { Pointer = pointer; BaseAddress = baseAddress; Size = size; }
    }
}
