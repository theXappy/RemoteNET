namespace RemoteNET.Server.Messages
{
    internal sealed record ServerErrorMessage
    {
        public string Error { get; init; }
        /// <summary>The name of a ConnectProblem, "memory", or null</summary>
        public string Kind { get; init; }
    }
}
