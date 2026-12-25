using System;
using System.Collections.Generic;
using System.Text.Json;
using RemoteNET.Processes;

namespace RemoteNET.Server
{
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
}
