using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using RemoteNET.Server.Messages;
using ScubaDiver.API;
using ScubaDiver.API.Exceptions;
using ScubaDiver.API.Interactions;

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
    public abstract class TargetSession : IDisposable
    {
        private const int AliveCheckMs = 5000;

        private readonly AttachedProcessMessage _target;
        private Timer _aliveCheck;
        private int _disposed;

        public int ProcessId => _target.Id;
        public string ProcessName => _target.Name;
        /// <summary>In UTC</summary>
        public DateTime? Started => _target.Started;
        /// <summary>"native", or a .NET version like "net8.0-windows"</summary>
        public string TargetFramework => _target.Runtime;
        public bool IsNativeTarget => _target.IsNative;
        /// <summary>The .NET side. On native targets this only shows the diver's own runtime</summary>
        public ManagedRemoteApp Managed { get; private set; }
        /// <summary>The native side. Null when the target's .NET version is too old for it</summary>
        public UnmanagedRemoteApp Native { get; private set; }
        public RemoteApp Main => IsNativeTarget ? Native : Managed;
        public IProcessMemory Memory { get; }

        /// <summary>Raised once, when the target ends or its diver stops answering</summary>
        public event Action<string> Lost;

        private protected TargetSession(AttachedProcessMessage target, IProcessMemory memory) => (_target, Memory) = (target, memory);

        /// <summary>Null when the target runs on another computer</summary>
        private protected virtual Process LocalProcess => null;

        private protected abstract bool HasEnded();

        /// <summary>Waits until one side of the diver is ready, and connects to it</summary>
        /// <returns>Null when it doesn't answer in time</returns>
        private protected abstract DiverCommunicator OpenDiver(bool native, CancellationToken cancellation);

        /// <summary>The files that the target has loaded</summary>
        public abstract IReadOnlyList<ProcessModuleInfoMessage> GetModules();

        /// <summary>Looks at a file next to one that the target has loaded</summary>
        /// <returns>Null when there is no such file</returns>
        public abstract TargetFileMessage DescribeFile(string path, bool hash = false);

        /// <summary>Makes a file of the target available on this computer</summary>
        /// <returns>Null when there is no such file</returns>
        public abstract string GetFile(string path);

        /// <summary>Connects a new session to both sides of the diver, or disposes it when that fails</summary>
        private protected static T Start<T>(T session, IProgress<string> progress, CancellationToken cancellation) where T : TargetSession
        {
            try
            {
                session.OpenBothSides(progress, cancellation);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        private void OpenBothSides(IProgress<string> progress, CancellationToken cancellation)
        {
            progress?.Report("Waiting for the diver");
            RemoteAppsHub hub = new();
            DiverCommunicator managed = Open(false, cancellation, out HelloResponse hello);
            if (managed != null)
                hub[RuntimeType.Managed] = Managed = new ManagedRemoteApp(LocalProcess, managed, hub);
            if (Managed == null)
            {
                bool ended = HasEnded();
                throw new ConnectException(ended ? ConnectProblem.Exited : ConnectProblem.NoAnswer,
                    ended ? "The process ended while connecting" : "The diver didn't answer in time");
            }

            progress?.Report("Loading the native side");
            if (IsNativeTarget || HasNativeDiver(hello))
            {
                DiverCommunicator native = Open(true, cancellation, out _);
                if (native != null)
                    hub[RuntimeType.Unmanaged] = Native = new UnmanagedRemoteApp(LocalProcess, native, hub);
            }
            if (IsNativeTarget && Native == null)
                throw new ConnectException(ConnectProblem.NoAnswer, "The native side of the diver didn't answer in time");

            _aliveCheck = new Timer(_ => CheckAlive(), null, AliveCheckMs, Timeout.Infinite);
        }

        private static bool HasNativeDiver(HelloResponse managed) =>
            Version.TryParse(managed.RuntimeVersion, out Version version) && version.Major >= 6;

        private DiverCommunicator Open(bool native, CancellationToken cancellation, out HelloResponse hello)
        {
            hello = null;
            DiverCommunicator communicator = OpenDiver(native, cancellation);
            if (communicator == null)
                return null;
            try
            {
                hello = communicator.Request<HelloResponse>("hello");
                // A previous client may have crashed
                communicator.ReleaseAll();
                if (communicator.RegisterClient())
                    return communicator;
                communicator.Dispose();
                return null;
            }
            catch (RemoteException ex)
            {
                communicator.Dispose();
                throw new ConnectException(ConnectProblem.OldDiver,
                    "This process was connected by an older version of RemoteNET. Restart it and try again", ex);
            }
        }

        private void CheckAlive()
        {
            // A side has no communicator when it was disposed on its own
            if (Managed.Communicator?.CheckAliveness() != false && Native?.Communicator?.CheckAliveness() != false)
            {
                try
                {
                    _aliveCheck.Change(AliveCheckMs, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                    // The session was disposed meanwhile
                }
                return;
            }
            if (_disposed != 0)
                return;
            string reason;
            try
            {
                reason = HasEnded() ? "The process has ended" : "The process stopped answering";
            }
            catch (ConnectException server)
            {
                reason = server.Message;
            }
            catch (Exception)
            {
                reason = "The process has ended";
            }
            Lost?.Invoke(reason);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _aliveCheck?.Dispose();
            Managed?.Dispose();
            Native?.Dispose();
            Memory.Dispose();
        }
    }
}
