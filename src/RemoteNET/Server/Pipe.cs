using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace RemoteNET.Server
{
    internal static class Pipe
    {
        /// <summary>Settings for connections that stay open and carry many small messages</summary>
        public static TcpClient Prepare(TcpClient client)
        {
            client.NoDelay = true;
            // Notices when the other machine disappears without a word
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            return client;
        }
    }
}
