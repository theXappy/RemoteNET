using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RemoteNET.Internal;
using RemoteNET.Utils;

namespace RemoteNET.Processes
{
    /// <summary>
    /// Finds the processes of one machine: this one (<see cref="LocalProcessLister"/>) or another (<see cref="RemoteMachine"/>)
    /// </summary>
    public interface IProcessLister
    {
        /// <summary>For people to read</summary>
        string MachineName { get; }

        /// <summary>All processes, with what is quick to find out. Fine to call every few seconds</summary>
        IReadOnlyList<ProcessInfo> List();

        /// <summary>A closer look at some processes, which takes a moment. Those that ended meanwhile are left out</summary>
        IReadOnlyList<ProcessDetails> Inspect(IReadOnlyCollection<int> ids);
    }

    public sealed record ProcessInfo
    {
        public int Id { get; init; }
        public int ParentId { get; init; }
        /// <summary>Without ".exe"</summary>
        public string Name { get; init; } = "";
        /// <summary>Title of its main window, or empty</summary>
        public string Title { get; init; } = "";
        /// <summary>In UTC. Null when the system doesn't tell</summary>
        public DateTime? Started { get; init; }
        /// <summary>Runs in the background for the system or another user</summary>
        public bool IsService { get; init; }
        /// <summary>A copy of a process' memory that a diver made to look at. It can't be connected</summary>
        public bool IsSnapshot { get; init; }
    }

    public sealed record ProcessDetails
    {
        public int Id { get; init; }
        /// <summary>"native", a .NET version like "net8.0-windows", or null when the process can't be opened</summary>
        public string Runtime { get; init; }
        /// <summary>Its files have C++ classes in the format of Microsoft's compiler, which is what RemoteNET can work with</summary>
        public bool HasMsvcClasses { get; init; }
        public DiverState ManagedDiver { get; init; }
        public DiverState NativeDiver { get; init; }

        /// <summary>For people to read: ".NET 8", ".NET Framework", "MSVC C++", "Native" or "No access"</summary>
        public string Kind => Runtime switch
        {
            null => "No access",
            "native" => HasMsvcClasses ? "MSVC C++" : "Native",
            _ when Runtime.StartsWith("net4") || Runtime.StartsWith("net3") => ".NET Framework",
            _ when Runtime.StartsWith("netcoreapp") => ".NET Core " + Runtime.Substring("netcoreapp".Length),
            _ => ".NET " + Runtime.Substring(3).Split('-')[0].Replace(".0", "")
        };
    }

    public static class ProcessListerExtensions
    {
        /// <summary>
        /// A process by its id or a part of its name. When several match, but all belong to one tree of
        /// processes with the same name, it is the root of that tree.
        /// </summary>
        /// <exception cref="ArgumentException">Nothing matches</exception>
        /// <exception cref="TooManyProcessesException">Several match</exception>
        public static ProcessInfo Find(this IProcessLister lister, string idOrName)
        {
            List<ProcessInfo> all = lister.List().Where(p => !p.IsSnapshot).ToList();
            if (int.TryParse(idOrName, out int id) && all.FirstOrDefault(p => p.Id == id) is { } exact)
                return exact;

            // An exact name wins over longer ones that contain it
            string name = idOrName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? idOrName.Substring(0, idOrName.Length - 4) : idOrName;
            List<ProcessInfo> matches = all.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                matches = all.Where(p => (p.Name + ".exe").Contains(idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                throw new ArgumentException($"Could not find any processes with the name filter '{idOrName}' on {lister.MachineName}");
            Dictionary<int, ProcessInfo> byId = all.ToDictionary(p => p.Id);
            List<ProcessInfo> roots = matches.Where(p => !byId.TryGetValue(p.ParentId, out ProcessInfo parent) || parent.Name != p.Name).ToList();
            if (roots.Count == 1)
                return roots[0];
            throw new TooManyProcessesException($"Several processes on {lister.MachineName} have '{idOrName}' in their name:\n" +
                                                string.Join("\n", matches.Select(p => $"\t({p.Id}) {p.Name}")) +
                                                "\nChoose one by its id, or with more of its name", Array.Empty<Process>());
        }
    }
}
