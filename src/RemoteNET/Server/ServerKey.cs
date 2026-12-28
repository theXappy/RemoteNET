using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RemoteNET.Server
{
    /// <summary>The secret that clients of a server need. Whoever has it can do everything on that machine that its user can</summary>
    public static class ServerKey
    {
        // Without letters and digits that look alike, because people may have to type it
        private const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteNET", "server-key");

        public static string Create() => string.Join("-", Enumerable.Range(0, 5).Select(_ => RandomNumberGenerator.GetString(Letters, 4)));

        /// <summary>The key of this user on this computer. It stays the same, so that clients can remember it</summary>
        public static string LoadOrCreate()
        {
            if (File.Exists(FilePath) && File.ReadAllText(FilePath).Trim() is { Length: > 0 } known)
                return known;
            string key = Create();
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, key);
            return key;
        }

        internal static string Normalize(string key) => (key ?? "").Replace("-", "").Replace(" ", "").ToUpperInvariant();

        internal static bool Matches(string expected, string actual) =>
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Normalize(expected)), Encoding.UTF8.GetBytes(Normalize(actual)));
    }
}
