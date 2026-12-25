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

        /// <summary>Passes everything on in both directions, until one side closes. Then closes both</summary>
        public static async Task Run(TcpClient a, TcpClient b, CancellationToken cancellation = default)
        {
            using (a)
            using (b)
            {
                try
                {
                    NetworkStream one = a.GetStream(), other = b.GetStream();
                    await await Task.WhenAny(one.CopyToAsync(other, cancellation), other.CopyToAsync(one, cancellation)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // One side is gone, which is how connections end
                }
            }
        }
    }
}
