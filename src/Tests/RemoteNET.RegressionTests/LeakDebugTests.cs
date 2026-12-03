// DEBUG BRANCH ONLY - diagnostics for the "one phantom instance per native type" issue.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using RemoteNET.Access;

namespace RemoteNET.RegressionTests
{
    [TestFixture, Category("LeakDebug")]
    public class LeakDebugTests
    {
        private const string Filter = "MsvcShop.exe!Shop::*";

        [Test]
        public void DiagnosePhantoms()
        {
            using TargetProcess target = TargetProcess.Launch("MsvcShop");
            Process p = target.Process;

            // Ground truth: real object addresses and their real vftables (first qword of each object).
            var real = new Dictionary<ulong, string>();
            foreach (string line in target.StdoutLines)
            {
                string[] parts = line.Trim().Split(' ');
                if (parts.Length == 3 && parts[0] == "OBJ")
                    real[Convert.ToUInt64(parts[2], 16)] = parts[1];
            }
            var vftToType = new Dictionary<ulong, string>();
            foreach (var kv in real)
                vftToType[ReadQword(p, kv.Key)!.Value] = kv.Value;
            Log("Real vftables: " + string.Join(", ", vftToType.Select(kv => $"{kv.Value}=0x{kv.Key:X}")));

            // Independent scan BEFORE injection: where do raw vftable values live?
            Log("=== Own scan BEFORE injection ===");
            var before = OwnScan(p, vftToType.Keys.ToHashSet());
            DumpOwnScan(p, before, real, vftToType);

            var app = (UnmanagedRemoteApp)RemoteAppFactory.Connect(p, RuntimeType.Unmanaged);
            Log("Connected.");

            Log("=== Own scan AFTER injection, before any query ===");
            var afterInject = OwnScan(p, vftToType.Keys.ToHashSet());
            DumpOwnScan(p, afterInject, real, vftToType);

            for (int round = 1; round <= 3; round++)
            {
                List<CandidateObject> hits = app.QueryInstances(Filter).ToList();
                var phantoms = hits.Where(h => !real.ContainsKey(h.Address)).ToList();
                Log($"=== Query round {round}: {hits.Count} hits, {phantoms.Count} phantoms ===");
                foreach (var ph in phantoms)
                {
                    Log($"PHANTOM 0x{ph.Address:X} {ph.TypeFullName}");
                    DescribeAddress(p, ph.Address, real, vftToType);
                }

                Log($"--- Own scan after query round {round} ---");
                var own = OwnScan(p, vftToType.Keys.ToHashSet());
                DumpOwnScan(p, own, real, vftToType);
            }

            Log("=== QueryTypes then own scan ===");
            Log("types: " + app.QueryTypes(Filter).Count());
            DumpOwnScan(p, OwnScan(p, vftToType.Keys.ToHashSet()), real, vftToType);

            Assert.Pass("Diagnostics only");
        }

        // ---------------------------------------------------------------------------------------

        private static void Log(string s) => TestContext.Progress.WriteLine("[LEAK] " + s);

        private static Dictionary<ulong, ulong> OwnScan(Process p, HashSet<ulong> values)
        {
            // location -> value
            var res = new Dictionary<ulong, ulong>();
            ulong addr = 0;
            while (addr < 0x7FFF_FFFF_FFFF && VirtualQueryEx(p.Handle, (IntPtr)addr, out MBI mbi, (uint)Marshal.SizeOf<MBI>()) != 0)
            {
                ulong size = (ulong)mbi.RegionSize;
                if (mbi.State == MEM_COMMIT && (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) == 0 && size < 0x4000_0000)
                {
                    byte[] buf = new byte[size];
                    if (ReadProcessMemory(p.Handle, (IntPtr)mbi.BaseAddress, buf, (IntPtr)buf.Length, out IntPtr read))
                    {
                        for (int i = 0; i + 8 <= (int)read; i += 8)
                        {
                            ulong v = BitConverter.ToUInt64(buf, i);
                            if (values.Contains(v))
                                res[(ulong)mbi.BaseAddress + (ulong)i] = v;
                        }
                    }
                }
                ulong next = (ulong)mbi.BaseAddress + size;
                if (next <= addr) break;
                addr = next;
            }
            return res;
        }

        private static void DumpOwnScan(Process p, Dictionary<ulong, ulong> found, Dictionary<ulong, string> real, Dictionary<ulong, string> vft)
        {
            var extra = found.Where(kv => !real.ContainsKey(kv.Key)).OrderBy(kv => kv.Key).ToList();
            Log($"own scan: {found.Count} locations hold a raw vftable, {extra.Count} are not real objects");
            foreach (var kv in extra)
            {
                Log($"  EXTRA 0x{kv.Key:X} holds {vft[kv.Value]} vftable");
                DescribeAddress(p, kv.Key, real, vft);
            }
        }

        private static void DescribeAddress(Process p, ulong address, Dictionary<ulong, string> real, Dictionary<ulong, string> vft)
        {
            VirtualQueryEx(p.Handle, (IntPtr)address, out MBI mbi, (uint)Marshal.SizeOf<MBI>());
            p.Refresh();
            string owner = ModuleOf(p, (ulong)mbi.AllocationBase) ?? "-";
            Log($"    region base=0x{(ulong)mbi.BaseAddress:X} allocBase=0x{(ulong)mbi.AllocationBase:X} size=0x{(ulong)mbi.RegionSize:X} " +
                $"type={TypeName(mbi.Type)} protect=0x{mbi.Protect:X} module={owner}");
            var sb = new StringBuilder();
            for (long off = -0x40; off < 0x40; off += 8)
            {
                ulong a = (ulong)((long)address + off);
                ulong? q = ReadQword(p, a);
                string note = "";
                if (q is ulong v)
                {
                    if (vft.TryGetValue(v, out string? t)) note = $"<- vftable {t}";
                    else if (real.TryGetValue(v, out string? r)) note = $"<- ptr to real {r}";
                    else if (ModuleOf(p, v) is string m) note = $"<- into {m}";
                    else if (v > 0x10000 && v < 0x7FFF_FFFF_FFFF && VirtualQueryEx(p.Handle, (IntPtr)v, out MBI m2, (uint)Marshal.SizeOf<MBI>()) != 0 && m2.State == MEM_COMMIT)
                        note = $"<- heap ptr (alloc 0x{(ulong)m2.AllocationBase:X})";
                    else if (v != 0) note = Ascii(v);
                }
                sb.AppendLine($"      {(off == 0 ? ">>" : "  ")} {off,5:+0;-0} 0x{a:X}: {(q is ulong x ? $"0x{x:X16}" : "????")} {note}");
            }
            Log(sb.ToString().TrimEnd());
        }

        private static string Ascii(ulong v)
        {
            byte[] b = BitConverter.GetBytes(v);
            return b.All(c => c == 0 || (c >= 0x20 && c < 0x7F)) ? "'" + Encoding.ASCII.GetString(b).Replace("\0", ".") + "'" : "";
        }

        private static string? ModuleOf(Process p, ulong addr)
        {
            try
            {
                foreach (ProcessModule m in p.Modules)
                {
                    ulong b = (ulong)m.BaseAddress;
                    if (addr >= b && addr < b + (ulong)m.ModuleMemorySize)
                        return $"{m.ModuleName}+0x{addr - b:X}";
                }
            }
            catch { }
            return null;
        }

        private static ulong? ReadQword(Process p, ulong addr)
        {
            byte[] b = new byte[8];
            return ReadProcessMemory(p.Handle, (IntPtr)addr, b, (IntPtr)8, out IntPtr r) && (long)r == 8 ? BitConverter.ToUInt64(b, 0) : null;
        }

        private static string TypeName(uint t) => t switch { 0x20000 => "PRIVATE", 0x40000 => "MAPPED", 0x1000000 => "IMAGE", _ => $"0x{t:X}" };

        private const uint MEM_COMMIT = 0x1000, PAGE_NOACCESS = 0x01, PAGE_GUARD = 0x100;

        [StructLayout(LayoutKind.Sequential)]
        private struct MBI
        {
            public IntPtr BaseAddress, AllocationBase;
            public uint AllocationProtect;
            public ushort PartitionId;
            public IntPtr RegionSize;
            public uint State, Protect, Type;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MBI lpBuffer, uint dwLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesRead);
    }
}
