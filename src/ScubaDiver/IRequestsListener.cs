using System;
using System.Net;

namespace ScubaDiver;

public interface IRequestsListener : IDisposable
{
    public event EventHandler<ScubaDiverMessage> RequestReceived;
    void Start();
    /// <summary>Listens at another address too, on the same port</summary>
    void Listen(IPAddress address);
    void Stop();
    void WaitForExit();
}