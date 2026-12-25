using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RemoteNET.Server;
using ScubaDiver.API;
using ScubaDiver.API.Exceptions;

namespace RemoteNET.Access
{
    public enum ConnectProblem
    {
        /// <summary>The target ended</summary>
        Exited,
        /// <summary>Windows doesn't let us open the target. It probably runs as administrator</summary>
        AccessDenied,
        /// <summary>A diver was injected before but no longer answers. The target must be restarted</summary>
        DiverNotResponding,
        /// <summary>The diver was started by a program whose token we can't read</summary>
        Unauthorized,
        /// <summary>The diver is from a version of RemoteNET without the features sessions need</summary>
        OldDiver,
        InjectionFailed,
        /// <summary>The diver was injected, but didn't answer in time</summary>
        NoAnswer,
        /// <summary>There is no rnet-server at the address, or it stopped</summary>
        ServerUnreachable,
        /// <summary>rnet-server wants another key</summary>
        WrongKey
    }

    public class ConnectException : Exception
    {
        public ConnectProblem Problem { get; }

        public ConnectException(ConnectProblem problem, string message, Exception inner = null) : base(message, inner)
        {
            Problem = problem;
        }
    }

    /// <summary>
    /// A connection to a target with everything it has to offer: its .NET side, its native side and its memory.
    /// Disposing it releases all that was held in the target, and leaves the diver ready for the next connection.
    /// </summary>
    public sealed class RemoteSession : IDisposable
    {
        private readonly Timer _keepAlive;
        private readonly Process _process;
        private readonly AttachedProcess _target;
        private int _disposed;

        public int ProcessId => _target.Id;
        public string ProcessName => _target.Name;
        /// <summary>In UTC</summary>
        public DateTime? Started => _target.Started;
        /// <summary>"native", or a .NET version like "net8.0-windows"</summary>
        public string TargetFramework => _target.Runtime;
        public bool IsNativeTarget => _target.IsNative;
        /// <summary>The .NET side. On native targets this only shows the diver's own runtime</summary>
        public RemoteInspector Managed { get; }
        /// <summary>The native side. Null when the target's .NET version is too old for it</summary>
        public RemoteInspector Native { get; }
        public RemoteInspector Main => IsNativeTarget ? Native : Managed;
        public RemoteMemory Memory { get; }

        /// <summary>Raised once, when the target ends or its diver stops answering</summary>
        public event Action<string> Lost;

        private RemoteSession(Process process, AttachedProcess target, RemoteInspector managed, RemoteInspector native)
        {
            (_process, _target, Managed, Native) = (process, target, managed, native);
            Memory = new RemoteMemory(target.Id);
            _keepAlive = new Timer(_ => KeepAlive(), null, 5000, 5000);
        }

        public static Task<RemoteSession> ConnectAsync(Process process, IProgress<string> progress = null,
            CancellationToken cancellation = default) => Task.Run(() => Connect(process, progress, cancellation), cancellation);

        private static RemoteSession Connect(Process process, IProgress<string> progress, CancellationToken cancellation)
        {
            AttachedProcess target = DiverSetup.Ensure(process, progress, cancellation);

            progress?.Report("Waiting for the diver");
            string sessionId = Guid.NewGuid().ToString("N");
            RemoteInspector Open(bool native) => RemoteSession.Open(process, target, sessionId, native, cancellation);
            RemoteInspector managed = Open(false);
            if (managed == null)
            {
                bool ended = process.HasExited;
                throw new ConnectException(ended ? ConnectProblem.Exited : ConnectProblem.NoAnswer,
                    ended ? "The process ended while connecting" : "The diver didn't answer in time");
            }

            progress?.Report("Loading the native side");
            bool canHostNative = target.IsNative || HasNativeDiver(managed);
            RemoteInspector native = canHostNative ? Open(true) : null;
            if (target.IsNative && native == null)
            {
                managed.Dispose();
                throw new ConnectException(ConnectProblem.NoAnswer, "The native side of the diver didn't answer in time");
            }
            return new RemoteSession(process, target, managed, native);
        }

        private static bool HasNativeDiver(RemoteInspector managed) =>
            Version.TryParse(managed.Hello.RuntimeVersion, out Version version) && version.Major >= 6;

        private static RemoteInspector Open(Process process, AttachedProcess target, string sessionId, bool native, CancellationToken cancellation)
        {
            const string here = "127.0.0.1";
            int port = (ushort)target.Id + (native ? 2 : 0);
            if (!RemoteAppFactory.WaitForDiver(process, here, port, cancellation))
                return null;
            DiverCommunicator communicator = new(here, port, token: target.Token);
            try
            {
                return new RemoteInspector(communicator, sessionId);
            }
            catch (RemoteException ex)
            {
                communicator.Dispose();
                throw ex.Message.Contains("Unauthorized")
                    ? new ConnectException(ConnectProblem.Unauthorized, "Another user connected to this process. Restart it and try again", ex)
                    : new ConnectException(ConnectProblem.OldDiver,
                        "This process was connected by an older version of RemoteNET. Restart it and try again", ex);
            }
        }

        private void KeepAlive()
        {
            try
            {
                Managed.Ping();
                Native?.Ping();
            }
            catch (Exception) when (_disposed != 0)
            {
            }
            catch (Exception ex)
            {
                _keepAlive.Change(Timeout.Infinite, Timeout.Infinite);
                string reason;
                try
                {
                    reason = _process.HasExited ? "The process has ended" : "The process stopped answering: " + ex.Message;
                }
                catch (Exception)
                {
                    reason = "The process has ended";
                }
                Lost?.Invoke(reason);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _keepAlive.Dispose();
            Managed.Dispose();
            Native?.Dispose();
            Memory.Dispose();
        }
    }
}
