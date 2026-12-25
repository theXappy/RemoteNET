using System;
using System.Collections.Generic;
using System.Text.Json;
using RemoteNET.Processes;

namespace RemoteNET.Server
{
    // What rnet-server and its clients send each other: HTTP with JSON, one port for everything.
    // A server for another system needs /hello, /processes and /inspect to be a process lister.
    // /attach, /wait and /tunnel make its processes connectable. The rest is optional.

    public sealed record ServerHello
    {
        public const int CurrentProtocol = 1;
        public int Protocol { get; init; }
        /// <summary>The name of the machine</summary>
        public string Machine { get; init; }
        /// <summary>"windows"</summary>
        public string System { get; init; }
    }

    internal sealed record ServerError
    {
        public string Error { get; init; }
        /// <summary>The name of a ConnectProblem, "memory", or null</summary>
        public string Kind { get; init; }
    }

    /// <summary>A process with a diver inside</summary>
    public sealed record AttachedProcess
    {
        public int Id { get; init; }
        public string Name { get; init; }
        public DateTime? Started { get; init; }
        /// <summary>"native", or a .NET version like "net8.0-windows"</summary>
        public string Runtime { get; init; }
        public bool IsNative { get; init; }
        /// <summary>What the diver wants to see with every request</summary>
        public string Token { get; init; }
    }

    /// <summary>A file that a process has loaded</summary>
    public sealed record ProcessModuleInfo(string Name, string Path, ulong Base, long Size);

    /// <summary>A file on the machine of the target</summary>
    public sealed record TargetFile
    {
        public string Path { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }
        public string FileVersion { get; init; }
        public string ProductVersion { get; init; }
        /// <summary>Only when asked for</summary>
        public string Sha256 { get; init; }
    }

    internal static class ServerJson
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    }
}
