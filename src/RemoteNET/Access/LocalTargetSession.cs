using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Server;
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

        public override IReadOnlyList<ProcessModuleInfoMessage> GetModules()
        {
            // A Process remembers its modules, and more may be loaded by now
            using Process now = Process.GetProcessById(ProcessId);
            return TargetFiles.Modules(now);
        }

        public override TargetFileMessage DescribeFile(string path, bool hash = false) => File.Exists(path) ? TargetFiles.Describe(path, hash) : null;

        public override string GetFile(string path) => File.Exists(path) ? path : null;
    }
}
