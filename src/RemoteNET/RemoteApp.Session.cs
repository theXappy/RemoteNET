using System;
using System.Threading;
using ScubaDiver.API.Interactions;

namespace RemoteNET;

/// <summary>
/// The session of this app in the target. What it keeps there is released when the app is disposed or its process ends.
/// </summary>
public abstract partial class RemoteApp
{
    private const int KeepAliveMs = 5000;

    private readonly object _sessionLock = new();
    private bool _sessionUsed;
    private bool _disposed;
    private Timer _keepAlive;

    private string SessionId { get; } = Guid.NewGuid().ToString("N");

    internal T Send<T>(string path, SessionRequest request) where T : class
    {
        lock (_sessionLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RemoteApp));
            _sessionUsed = true;
            _keepAlive ??= new Timer(_ => TryKeepAlive(), null, KeepAliveMs, KeepAliveMs);
        }
        request.Session = SessionId;
        return Communicator.Request<T>(path, request);
    }

    /// <exception cref="Exception">The target or its diver is gone</exception>
    internal void KeepAlive() => Send<object>("session_ping", new SessionRequest());

    private void TryKeepAlive()
    {
        try
        {
            KeepAlive();
        }
        catch
        {
            // Without a target there is nothing to keep
        }
    }

    protected void EndSession()
    {
        lock (_sessionLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _keepAlive?.Dispose();
        }
        if (!_sessionUsed)
            return;
        try
        {
            Communicator.Request<object>("session_end", new SessionRequest { Session = SessionId });
        }
        catch
        {
            // The target may be gone
        }
    }
}
