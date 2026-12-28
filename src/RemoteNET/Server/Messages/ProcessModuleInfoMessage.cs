namespace RemoteNET.Server.Messages
{
    /// <summary>A file that a process has loaded</summary>
    public sealed record ProcessModuleInfoMessage(string Name, string Path, ulong Base, long Size);
}
