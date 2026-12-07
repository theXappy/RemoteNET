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
    public unsafe class MemoryScanner
    {
        public HANDLE _processHandle;
        private bool _is32Bit;

        public MemoryScanner()
        {
            Process process = Process.GetCurrentProcess();
            _processHandle = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_ALL_ACCESS, true, (uint)process.Id);
            if (_processHandle.IsNull) throw new TricksterException();

            BOOL is32Bit;
            PInvoke.IsWow64Process(_processHandle, &is32Bit);
            _is32Bit = is32Bit;

            _ = ManagedHeapRanges.Instance;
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
        // Self-inflicted phantoms
        //
        // The scan runs inside the target, so any copy of a vftable pointer the diver writes to memory is found by
        // the scan and reported as an instance ("phantom"). Copying regions into scratch buffers, a stack slot
        // holding the value just read, or a managed object holding a vftable address all did this.
        // So the scan never handles a raw vftable address:
        //  * The vftables arrive xored (xorMask) and are re-masked with a fresh random key per scan
        //    (xored ^ (xorMask ^ key) == vftable ^ key) into a native hash set the scan kernel reads.
        //  * The kernel (ScanKernel_*.asm in MsvcOffensiveGcHelper) reads memory in place - no copies - and masks each
        //    slot straight from memory (`xor reg, [mem]`), so the raw value never even reaches a register. It only
        //    writes hit records: { slot address, set index }.
        //  * The diver's own .NET heap is skipped: native objects never live there, and the diver's managed objects
        //    (e.g. parsed export tables) may hold vftable addresses that the diver did not pass through the scanner.
        // Each hit is re-checked once the scan is over, with the same kernel, to drop objects freed mid-scan.
        //

        [StructLayout(LayoutKind.Sequential)]
        private struct ScanState
        {
            public nuint Cur;
            public nuint End;
            public nuint Table;
            public nuint TableMask;
            public nuint Key;
            public nuint HitsCur;
            public nuint HitsEnd;
            public nuint FilterMask;   // AVX2 pre-filter (x64): bits every masked vftable agrees on; 0 = no filter
            public nuint FilterValue;
        }

        [DllImport("MsvcOffensiveGcHelper.dll", EntryPoint = "ScanInPlace", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ScanInPlace(ScanState* state);

        private const int HitBufferRecords = 256;

        /// <summary>A masked vftable set for one scan: the native hash set and, per slot, the caller's xored value.</summary>
        private sealed class MaskedVftableSet : IDisposable
        {
            public nuint* Table;
            public nuint TableMask;
            public nuint Key;
            public nuint FilterMask;
            public nuint FilterValue;
            public nuint[] XoredBySlot;

            public MaskedVftableSet(IReadOnlyCollection<nuint> xoredVftables, nuint xorMask, bool is32Bit)
            {
                int size = 16;
                while (size < xoredVftables.Count * 4)
                    size *= 2;
                TableMask = (nuint)(size - 1);
                int shift = is32Bit ? 2 : 3; // must match the kernel's hash
                Table = (nuint*)NativeMemory.AllocZeroed((nuint)size, (nuint)sizeof(nuint));
                XoredBySlot = new nuint[size];
                while (true)
                {
                    Key = NewKey(is32Bit);
                    // xored ^ (xorMask ^ key) == vftable ^ key: the raw vftable is never computed.
                    nuint remask = xorMask ^ Key;
                    bool ok = true;
                    foreach (nuint xored in xoredVftables)
                    {
                        nuint masked = xored ^ remask;
                        if (masked == 0) { ok = false; break; } // 0 marks empty slots; pick another key
                        nuint slot = (masked >> shift) & TableMask;
                        while (Table[slot] != 0 && Table[slot] != masked)
                            slot = (slot + 1) & TableMask;
                        Table[slot] = masked;
                        XoredBySlot[slot] = xored;
                    }
                    if (ok)
                        break;
                    new Span<nuint>(Table, size).Clear();
                    Array.Clear(XoredBySlot);
                }

                // Pre-filter for the AVX2 kernel: the bits on which all masked vftables agree, found from the
                // masked values only. A slot can be a hit only if its masked value has the same bits there.
                if (!is32Bit)
                {
                    nuint first = 0, agree = ~(nuint)0;
                    bool any = false;
                    for (int i = 0; i < size; i++)
                    {
                        if (Table[i] == 0) continue;
                        if (!any) { first = Table[i]; any = true; }
                        agree &= ~(Table[i] ^ first);
                    }
                    FilterMask = any ? agree : 0;
                    FilterValue = first & FilterMask;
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
                nuint* hits = stackalloc nuint[HitBufferRecords * 2];
                ScanState state = new()
                {
                    Cur = start, End = end, Table = (nuint)Table, TableMask = TableMask, Key = Key,
                    HitsCur = (nuint)hits, HitsEnd = (nuint)(hits + HitBufferRecords * 2),
                    FilterMask = FilterMask, FilterValue = FilterValue,
                };
                while (true)
                {
                    int rc = ScanInPlace(&state);
                    for (nuint* record = hits; record < (nuint*)state.HitsCur; record += 2)
                        onHit(record[0], XoredBySlot[(int)record[1]]);
                    state.HitsCur = (nuint)hits;
                    if (rc != 1)
                        break;
                }
            }


            public void Dispose()
            {
                if (Table != null)
                {
                    NativeMemory.Free(Table);
                    Table = null;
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

            ManagedHeapRanges.Instance.Probe();
            RangeSet managedHeap = new(ManagedHeapRanges.Instance.Ranges);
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
            managedHeap = new(ManagedHeapRanges.Instance.Ranges); // include segments created during the scan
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
    /// </summary>
    internal sealed unsafe class ManagedHeapRanges : System.Diagnostics.Tracing.EventListener
    {
        private const string RuntimeEventSource = "Microsoft-Windows-DotNETRuntime";
        private const System.Diagnostics.Tracing.EventKeywords GcKeyword = (System.Diagnostics.Tracing.EventKeywords)0x1;

        private static readonly Lazy<ManagedHeapRanges> _instance = new(() => new ManagedHeapRanges());
        public static ManagedHeapRanges Instance => _instance.Value;

        // Allocation (reservation) base -> end, for every segment reservation seen.
        private readonly ConcurrentDictionary<ulong, ulong> _reservations = new();

        private ManagedHeapRanges()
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
