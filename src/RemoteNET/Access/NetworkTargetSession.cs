using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Processes;
using RemoteNET.Server.Messages;
using ScubaDiver.API;

namespace RemoteNET.Access
{
    /// <summary>A connection to a process on another computer</summary>
    public sealed class NetworkTargetSession : TargetSession
    {
        /// <summary>The computer that the target runs on</summary>
        public RemoteMachine Machine { get; }

        private NetworkTargetSession(RemoteMachine machine, AttachedProcessMessage target) : base(target, new NetworkProcessMemory(machine, target.Id))
        {
            Machine = machine;
        }

        /// <summary>The machine must stay open as long as the session</summary>
        /// <exception cref="ConnectException" />
        public static Task<NetworkTargetSession> ConnectAsync(RemoteMachine machine, int processId, IProgress<string> progress = null,
            CancellationToken cancellation = default) => Task.Run(() =>
        {
            progress?.Report($"Preparing the process on {machine.MachineName}");
            AttachedProcessMessage target = machine.Attach(processId, cancellation);
            return Start(new NetworkTargetSession(machine, target), progress, cancellation);
        }, cancellation);

        private protected override bool HasEnded() => !Machine.List().Any(p => p.Id == ProcessId && p.Started == Started);

        private protected override DiverCommunicator OpenDiver(bool native, CancellationToken cancellation) =>
            Machine.WaitForDiver(ProcessId, native, cancellation) ? Machine.Open(ProcessId, native) : null;

        public override IReadOnlyList<ProcessModuleInfoMessage> GetModules() => Machine.Modules(ProcessId);

        public override TargetFileMessage DescribeFile(string path, bool hash = false) => Machine.Describe(ProcessId, path, hash);

        /// <summary>Copies the file to this computer. Copies are kept for the next time</summary>
        public override string GetFile(string path)
        {
            TargetFileMessage file = DescribeFile(path);
            if (file == null)
                return null;
            string which = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{Machine.MachineName}|{path.ToLowerInvariant()}|{file.Size}|{file.Modified.Ticks}"))).Substring(0, 24);
            string copy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteNET", "files", which, path.Substring(path.LastIndexOf('\\') + 1));
            if (!File.Exists(copy))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                string part = copy + "." + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(part, Machine.Download(ProcessId, path));
                File.Move(part, copy, true);
            }
            return copy;
        }
    }
}
