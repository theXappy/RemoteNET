using System;

namespace RemoteNET.Server.Messages
{
    /// <summary>A file on the machine of the target</summary>
    public sealed record TargetFileMessage
    {
        public string Path { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }
        public string FileVersion { get; init; }
        public string ProductVersion { get; init; }
        /// <summary>Only when asked for</summary>
        public string Sha256 { get; init; }
    }
}
