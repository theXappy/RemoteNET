using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Server.Messages;
using ScubaDiver.API;

namespace RemoteNET.Access
{
    /// <summary>A connection to a process on this computer</summary>
    public sealed class LocalTargetSession : TargetSession
    {
        private readonly Process _process;

        private LocalTargetSession(Process process, AttachedProcessMessage target) : base(target, new LocalProcessMemory(target.Id))
        {
            _process = process;
        }

        /// <exception cref="ConnectException" />
        public static Task<LocalTargetSession> ConnectAsync(Process process, IProgress<string> progress = null,
            CancellationToken cancellation = default) => Task.Run(() =>
        {
            AttachedProcessMessage target = DiverSetup.Ensure(process, progress, cancellation);
            return Start(new LocalTargetSession(process, target), progress, cancellation);
        }, cancellation);

        private protected override Process LocalProcess => _process;

        private protected override bool HasEnded() => _process.HasExited;

        private protected override DiverCommunicator OpenDiver(bool native, CancellationToken cancellation)
        {
            const string here = "127.0.0.1";
            int port = (ushort)ProcessId + (native ? 2 : 0);
            return RemoteAppFactory.WaitForDiver(_process, here, port, cancellation) ? new DiverCommunicator(here, port) : null;
        }
    }
}
