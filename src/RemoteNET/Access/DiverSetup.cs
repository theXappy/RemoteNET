using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RemoteNET.Internal;
using RemoteNET.Internal.Extensions;
using RemoteNET.Server;
using ScubaDiver.API;

namespace RemoteNET.Access
{
    /// <summary>
    /// Native programs get a .NET runtime along with a diver, and then look like .NET programs.
    /// This remembers which ones were native before.
    /// </summary>
    internal static class NativeMark
    {
        private static string PathFor(Process process) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteNET", "native",
            $"{process.Id}_{process.StartTime.ToUniversalTime().Ticks}");

        public static bool IsOn(Process process) => File.Exists(PathFor(process));

        public static void Set(Process process)
        {
            string path = PathFor(process);
            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            foreach (string old in Directory.GetFiles(folder))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > TimeSpan.FromDays(14))
                    File.Delete(old);
            }
            File.WriteAllText(path, "");
        }
    }

    /// <summary>Puts a diver into a process of this computer, unless there is one</summary>
    internal static class DiverSetup
    {
        /// <exception cref="ConnectException" />
        public static AttachedProcess Ensure(Process process, IProgress<string> progress, CancellationToken cancellation)
        {
            progress?.Report("Looking at the process");
            string framework;
            bool isNative;
            DiverState state;
            try
            {
                if (process.HasExited)
                    throw new ConnectException(ConnectProblem.Exited, "The process has ended");
                state = DiverDiscovery.QueryStatus(process, "127.0.0.1", (ushort)process.Id);
                framework = process.GetSupportedTargetFramework();
                // A native target has a .NET runtime too, once our diver is inside
                isNative = framework == "native" || NativeMark.IsOn(process);
            }
            catch (Win32Exception ex)
            {
                throw new ConnectException(ConnectProblem.AccessDenied,
                    "Windows doesn't allow access to this process. It may be running as administrator", ex);
            }

            if (state is DiverState.Corpse or DiverState.HollowSnapshot)
                throw new ConnectException(ConnectProblem.DiverNotResponding,
                    "This process was connected before, but no longer answers. Restart it and try again");

            if (state == DiverState.NoDiver)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    RemoteAppFactory.RunStrategy(process, (ushort)process.Id,
                        new ConnectionConfig { Strategy = ConnectionStrategy.DllInjection }, progress);
                }
                catch (Exception ex)
                {
                    throw new ConnectException(ConnectProblem.InjectionFailed, "Injecting into the process failed: " + ex.Message, ex);
                }
            }
            return new AttachedProcess
            {
                Id = process.Id, Name = process.ProcessName, Started = process.StartTime.ToUniversalTime(),
                Runtime = isNative ? "native" : framework, IsNative = isNative, Token = DiverTokens.Load(process)
            };
        }
    }
}
