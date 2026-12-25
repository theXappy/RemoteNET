using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ScubaDiver.API
{
    /// <summary>
    /// The secret a client must send with every request to a diver. It is created when the diver is injected and
    /// kept in the user's profile, so only programs of the same user can control the target.
    /// </summary>
    public static class DiverTokens
    {
        /// <summary>Name of the query parameter that carries the token</summary>
        public const string QueryParameter = "auth";

        private static string Folder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteNET", "tokens");

        private static string PathFor(Process target) =>
            Path.Combine(Folder, $"{target.Id}_{target.StartTime.ToUniversalTime().Ticks}");

        public static string Create()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "");
        }

        public static void Save(Process target, string token)
        {
            Directory.CreateDirectory(Folder);
            RemoveStale();
            File.WriteAllText(PathFor(target), token);
        }

        /// <returns>The token of the diver in this process, or null when there is none</returns>
        public static string Load(Process target)
        {
            try
            {
                string path = PathFor(target);
                return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            }
            catch (Exception)
            {
                // The process is gone, or belongs to another user
                return null;
            }
        }

        /// <summary>Compares without revealing, through timing, how much of the token was right</summary>
        public static bool Matches(string expected, string actual)
        {
            if (expected == null || actual == null || expected.Length != actual.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < expected.Length; i++)
                difference |= expected[i] ^ actual[i];
            return difference == 0;
        }

        private static void RemoveStale()
        {
            try
            {
                var running = Process.GetProcesses().Select(p => p.Id.ToString()).ToList();
                foreach (string file in Directory.GetFiles(Folder))
                {
                    if (!running.Contains(Path.GetFileName(file).Split('_')[0]))
                        File.Delete(file);
                }
            }
            catch (Exception)
            {
                // Only housekeeping
            }
        }
    }
}
