using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using ScubaDiver.API.Interactions;

namespace ScubaDiver.API
{
    /// <summary>
    /// The session of this client in the diver. What it holds there is released when the communicator is disposed, or
    /// when this process ends.
    /// </summary>
    public partial class DiverCommunicator
    {
        private const int KeepAliveMs = 5000;

        private readonly ConcurrentQueue<ObjectOrRemoteAddress> _toRelease = new();
        private readonly object _sessionLock = new();
        private Timer? _keepAlive;
        private bool _disposed;
        private int _lost;

        /// <summary>Compare with <see cref="CallRecord.CausedBy"/> to recognize calls that this client made itself</summary>
        public string SessionId { get; } = Guid.NewGuid().ToString("N");

        /// <summary>Raised once, when the diver stops answering. Only noticed after the first request of the session</summary>
        public event Action<Exception>? Lost;

        /// <summary>Sends a request that belongs to our session. From the first one on, the session is kept alive</summary>
        /// <exception cref="Exceptions.RemoteException">The diver reported an error</exception>
        public TResponse Request<TResponse>(string path, SessionRequest request) where TResponse : class
        {
            lock (_sessionLock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(DiverCommunicator));
                _keepAlive ??= new Timer(_ => TryKeepAlive(), null, KeepAliveMs, Timeout.Infinite);
            }
            request.Session = SessionId;
            return Request<TResponse>(path, (object)request);
        }

        /// <summary>Lets the diver release an object that we no longer use, together with the next sign of life</summary>
        public void ReleaseLater(ObjectOrRemoteAddress held) => _toRelease.Enqueue(held);

        /// <summary>Tells the diver that we're still here. Happens by itself every few seconds</summary>
        public void KeepAlive()
        {
            List<ObjectOrRemoteAddress> released = new();
            while (_toRelease.TryDequeue(out ObjectOrRemoteAddress next))
                released.Add(next);
            if (released.Count > 0)
                Request<object>("release", new ObjectsRequest { Objects = released });
            else
                Request<object>("session_ping", new SessionRequest());
        }

        private void TryKeepAlive()
        {
            try
            {
                KeepAlive();
            }
            catch (Exception ex)
            {
                if (!_disposed && Interlocked.Exchange(ref _lost, 1) == 0)
                    Lost?.Invoke(ex);
            }
            lock (_sessionLock)
            {
                if (!_disposed)
                    _keepAlive!.Change(KeepAliveMs, Timeout.Infinite);
            }
        }

        private void EndSession()
        {
            lock (_sessionLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _keepAlive?.Dispose();
            }
            if (_keepAlive == null)
                return;
            try
            {
                Request<object>("session_end", (object)new SessionRequest { Session = SessionId });
            }
            catch
            {
                // The target may be gone
            }
        }
    }
}
