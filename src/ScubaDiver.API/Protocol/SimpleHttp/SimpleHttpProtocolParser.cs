using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ScubaDiver.API.Protocol.SimpleHttp
{
    public class SimpleHttpProtocolParser
    {
        public static HttpRequestSummary? ReadRequest(NetworkStream networkStream, CancellationToken token) => Read<HttpRequestSummary>(networkStream, token);
        public static HttpResponseSummary? ReadResponse(NetworkStream networkStream, CancellationToken token) => Read<HttpResponseSummary>(networkStream, token);

        public static T Read<T>(NetworkStream networkStream, CancellationToken token)
        {
            object res;
            MemoryStream memoryStream = new MemoryStream();

            if (token.IsCancellationRequested)
                throw new OperationCanceledException(token);

            ReadHttpMessageFromStream(networkStream, memoryStream);
            byte[] requestData = memoryStream.ToArray();

            int numConsumed;
            if (typeof(T) == typeof(HttpRequestSummary))
            {
                numConsumed = SimpleHttpEncoder.TryParseHttpRequest(requestData, out HttpRequestSummary summary);
                res = summary;
            }
            else if (typeof(T) == typeof(HttpResponseSummary))
            {
                numConsumed = SimpleHttpEncoder.TryParseHttpResponse(requestData, out HttpResponseSummary summary);
                res = summary;
            }
            else
            {
                throw new NotSupportedException(
                    $"{nameof(SimpleHttpProtocolParser)} only supports reading {nameof(HttpRequestSummary)} or {nameof(HttpResponseSummary)}");
            }

            if (numConsumed == 0)
            {
                string request;
                try
                {
                    request = Encoding.UTF8.GetString(requestData);
                }
                catch (Exception ex)
                {
                    request = $"**Error decoding request: {ex}**";
                }

                throw new Exception($"SimpleHttpEncoder failed to parse request. Request: '{request}'");
            }

            return (T)res;
        }

        public static void ReadHttpMessageFromStream(Stream input, MemoryStream output, int limit = int.MaxValue)
        {
            // The header ends at the first empty line. Bytes are read one at a time because messages share the stream.
            byte[] terminator = { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' };
            int matched = 0;
            while (matched < terminator.Length)
            {
                int current = input.ReadByte();
                if (current == -1)
                    throw new IOException("Unexpected end of stream while reading request header.");
                output.WriteByte((byte)current);
                if (output.Length > limit)
                    throw new IOException("The message is too long.");
                if (current == terminator[matched])
                    matched++;
                else
                    matched = current == terminator[0] ? 1 : 0;
            }

            int contentLength = 0;
            string header = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            foreach (string line in header.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && line.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line.Substring(colon + 1).Trim());
            }

            if (contentLength < 0 || contentLength > limit)
                throw new IOException("The message is too long.");
            byte[] body = new byte[contentLength];
            int bytesRead = 0;
            while (bytesRead < contentLength)
            {
                int bytesReadThisTime = input.Read(body, bytesRead, contentLength - bytesRead);
                if (bytesReadThisTime == 0)
                    throw new IOException("Unexpected end of stream while reading request body.");
                bytesRead += bytesReadThisTime;
            }
            output.Write(body, 0, contentLength);
        }

        public static void WriteRequest(NetworkStream networkStream, HttpRequestSummary summary) => Write(networkStream, summary);
        public static void WriteResponse(NetworkStream networkStream, HttpResponseSummary summary) => Write(networkStream, summary);

        public static void Write<T>(NetworkStream networkStream, T summary)
        {
            byte[] encoded;

            bool success;
            if (summary is HttpRequestSummary reqSummary)
            {
                success = SimpleHttpEncoder.TryEncodeHttpRequest(reqSummary, out encoded);
            }
            else if (summary is HttpResponseSummary respSummary)
            {
                success = SimpleHttpEncoder.TryEncodeHttpResponse(respSummary, out encoded);
            }
            else
            {
                throw new NotSupportedException(
                    $"{nameof(SimpleHttpProtocolParser)} only supports reading {nameof(HttpRequestSummary)} or {nameof(HttpResponseSummary)}");
            }

            if (!success)
            {
                throw new Exception(
                    $"SimpleHttpEncoder failed to encode our summary of type '{summary.GetType().Name}'. Summary: {summary}");
            }

            networkStream.Write(encoded, 0, encoded.Length);
        }
    }
}
