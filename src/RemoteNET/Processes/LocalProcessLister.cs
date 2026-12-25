using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RemoteNET.Access;
using RemoteNET.Internal;
using RemoteNET.Internal.Extensions;

namespace RemoteNET.Processes
{
    /// <summary>The processes of this computer. For Windows</summary>
    public sealed class LocalProcessLister : IProcessLister
    {
        public static LocalProcessLister Instance { get; } = new();

        private LocalProcessLister() { }

        public string MachineName => "this computer";

        public IReadOnlyList<ProcessInfo> List()
        {
            int own = Environment.ProcessId;
            using Process self = Process.GetCurrentProcess();
            int session = self.SessionId;
            Dictionary<int, int> parents = Parents();
            Dictionary<int, string> hosted = HostedWindows.Titles();
            List<ProcessInfo> result = new();
            foreach (Process process in Process.GetProcesses())
            {
                using (process)
                {
                    // 0 and 4 aren't programs, but Windows itself
                    if (process.Id is 0 or 4 || process.Id == own)
                        continue;
                    string title = "";
                    bool service = false, snapshot = false;
                    DateTime? started = null;
                    try
                    {
                        snapshot = process.Threads.Count == 0;
                        service = process.SessionId != session;
                        // The frame of a Store app isn't the app
                        title = process.ProcessName == "ApplicationFrameHost" ? ""
                            : process.MainWindowTitle is { Length: > 0 } window ? window
                            : hosted.TryGetValue(process.Id, out string inFrame) ? inFrame : "";
                        started = process.StartTime.ToUniversalTime();
                    }
                    catch (Exception)
                    {
                        // Protected, or gone
                    }
                    result.Add(new ProcessInfo
                    {
                        Id = process.Id, ParentId = parents.TryGetValue(process.Id, out int parent) ? parent : 0, Name = process.ProcessName,
                        Title = title, Started = started, IsService = service, IsSnapshot = snapshot
                    });
                }
            }
            return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToList();
        }

        public IReadOnlyList<ProcessDetails> Inspect(IReadOnlyCollection<int> ids)
        {
            // A diver listens on the port with the number of its process
            HashSet<int> ports = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(l => l.Port).ToHashSet();
            ProcessDetails[] result = new ProcessDetails[ids.Count];
            int[] list = ids.ToArray();
            Parallel.For(0, list.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => result[i] = Inspect(list[i], ports));
            // Another process of the same program may have shown more than this one did
            for (int i = 0; i < result.Length; i++)
            {
                if (result[i] is { Runtime: "native", HasMsvcClasses: false })
                    result[i] = Inspect(list[i], ports) ?? result[i];
            }
            return result.Where(d => d != null).ToList();
        }

        private static ProcessDetails Inspect(int id, HashSet<int> ports)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(id);
            }
            catch (ArgumentException)
            {
                return null;
            }
            using (process)
            {
                string runtime = null;
                bool msvc = false;
                DiverState managed = DiverState.NoDiver, native = DiverState.NoDiver;
                try
                {
                    _ = process.Handle; // Fails for processes that we can't open
                    // Once a diver is inside, native programs have a .NET runtime too
                    runtime = NativeMark.IsOn(process) ? "native" : process.GetSupportedTargetFramework();
                    if (runtime == "native")
                        msvc = MsvcClasses.AreIn(process);
                    if (ports.Contains((ushort)id))
                        DiverDiscovery.QueryStatus(process, out managed, out native);
                }
                catch (Exception)
                {
                    // Protected, or gone. What we know so far is still right
                }
                return new ProcessDetails { Id = id, Runtime = runtime, HasMsvcClasses = msvc, ManagedDiver = managed, NativeDiver = native };
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size, Usage, Id;
            public nint Heap;
            public uint Module, Threads, ParentId;
            public int Priority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string File;
        }

        [DllImport("kernel32.dll")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

        private static Dictionary<int, int> Parents()
        {
            Dictionary<int, int> parents = new();
            const uint processes = 2;
            nint snapshot = CreateToolhelp32Snapshot(processes, 0);
            if (snapshot == -1)
                return parents;
            ProcessEntry entry = new() { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                parents[(int)entry.Id] = (int)entry.ParentId;
            CloseHandle(snapshot);
            return parents;
        }
    }
}
