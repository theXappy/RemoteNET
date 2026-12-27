using System;

namespace RemoteNET.Server.Messages
{
    /// <summary>A process with a diver inside</summary>
    public sealed record AttachedProcessMessage
    {
        public int Id { get; init; }
        public string Name { get; init; }
        public DateTime? Started { get; init; }
        /// <summary>"native", or a .NET version like "net8.0-windows"</summary>
        public string Runtime { get; init; }
        public bool IsNative { get; init; }
    }
}
