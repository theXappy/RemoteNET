using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using RemoteNET.Server.Messages;

namespace RemoteNET.Server
{
    internal static class TargetFiles
    {
        public static List<ProcessModuleInfoMessage> Modules(Process process)
        {
            try
            {
                return process.Modules.Cast<ProcessModule>()
                    .Select(m => new ProcessModuleInfoMessage(m.ModuleName, m.FileName, (ulong)m.BaseAddress, m.ModuleMemorySize)).ToList();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                throw new IOException("The files of the process can't be listed: " + ex.Message, ex);
            }
        }

        public static TargetFileMessage Describe(string path, bool hash)
        {
            FileInfo file = new(path);
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            string sha = null;
            if (hash)
            {
                using FileStream stream = MachineServer.Open(path);
                sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            return new TargetFileMessage { Path = path, Size = file.Length, Modified = file.LastWriteTimeUtc, FileVersion = version.FileVersion, ProductVersion = version.ProductVersion, Sha256 = sha };
        }
    }
}
