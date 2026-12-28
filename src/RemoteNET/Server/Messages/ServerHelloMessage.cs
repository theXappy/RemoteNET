namespace RemoteNET.Server.Messages
{
    public sealed record ServerHelloMessage
    {
        public const int CurrentProtocol = 1;
        public int Protocol { get; init; }
        /// <summary>The name of the machine</summary>
        public string Machine { get; init; }
        /// <summary>"windows"</summary>
        public string System { get; init; }
    }
}
