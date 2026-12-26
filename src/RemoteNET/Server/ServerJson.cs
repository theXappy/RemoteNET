using System.Text.Json;

namespace RemoteNET.Server
{
    internal static class ServerJson
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    }
}
