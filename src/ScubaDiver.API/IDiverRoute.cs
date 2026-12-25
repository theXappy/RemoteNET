using System.Net.Sockets;

namespace ScubaDiver.API
{
    /// <summary>A way to a diver that can't be reached directly, and from it back to us</summary>
    public interface IDiverRoute
    {
        /// <summary>A new connection to the diver</summary>
        TcpClient Connect();

        /// <summary>Lets the diver connect to a port of this computer, until <see cref="CloseCallbacks"/></summary>
        /// <returns>The port that the diver has to use instead, at its own 127.0.0.1</returns>
        int OpenCallbacks(int localPort);

        void CloseCallbacks();
    }
}
