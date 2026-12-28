using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;

namespace RemoteNET;

/// <summary>
/// The session of this app in the target. What it keeps there is released when the app is disposed or its process ends.
/// </summary>
public abstract partial class RemoteApp
{
    private const int KeepAliveMs = 5000;

    private readonly ConcurrentQueue<ObjectOrRemoteAddress> _toRelease = new();
    private readonly object _sessionLock = new();
    private bool _sessionUsed;
    private bool _disposed;
    private Timer _keepAlive;

    /// <summary>Compare with <see cref="CallRecord.CausedBy"/> to recognize calls that this app made itself</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString("N");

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

    /// <summary>Lets the target delete an object that we no longer use. Happens by itself when the proxy is collected</summary>
    internal void ReleaseLater(ObjectOrRemoteAddress held) => _toRelease.Enqueue(held);

    /// <exception cref="Exception">The target or its diver is gone</exception>
    internal void KeepAlive()
    {
        List<ObjectOrRemoteAddress> released = new();
        while (_toRelease.TryDequeue(out ObjectOrRemoteAddress next))
            released.Add(next);
        if (released.Count > 0)
            Send<object>("release", new ObjectsRequest { Objects = released });
        else
            Send<object>("session_ping", new SessionRequest());
    }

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
