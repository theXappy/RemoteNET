using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using RemoteNET.Internal;
using RemoteNET.Internal.Extensions;
using RemoteNET.Server.Messages;

namespace RemoteNET.Access
{
    /// <summary>Puts a diver into a process of this computer, unless there is one</summary>
    internal static class DiverSetup
    {
        /// <exception cref="ConnectException" />
        public static AttachedProcessMessage Ensure(Process process, IProgress<string> progress, CancellationToken cancellation)
        {
            progress?.Report("Looking at the process");
            string framework;
            DiverState state;
            try
            {
                if (process.HasExited)
                    throw new ConnectException(ConnectProblem.Exited, "The process has ended");
                state = DiverDiscovery.QueryStatus(process, "127.0.0.1", (ushort)process.Id);
                framework = process.GetSupportedTargetFramework();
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
            return new AttachedProcessMessage
            {
                Id = process.Id, Name = process.ProcessName, Started = process.StartTime.ToUniversalTime(),
                Runtime = framework, IsNative = framework == "native"
            };
        }
    }
}
