using InjectableDotNetHost.Injector;
using RemoteNET.Internal.Extensions;
using RemoteNET.Properties;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace RemoteNET.Access;

[DebuggerDisplay($"Kit ({nameof(RemoteNetAppDataDir)})")]
public class InjectionToolKit
{
    public string RemoteNetAppDataDir { get; set; }
    public string InjectorPath { get; set; }
    public string UnmanagedAdapterPath { get; set; }
    public string ScubaDiverDllPath { get; set; }
    public string InjectableDummyPath { get; set; }
    public string LifeboatExePath { get; set; }

    private InjectionToolKit(string remoteNetAppDataDir, bool is64Bit, string targetDotNetVer)
    {
        RemoteNetAppDataDir = remoteNetAppDataDir;

        GetNativeTools(is64Bit);
        GetScubaDiver(is64Bit, targetDotNetVer);
        GetLifeboat();

        // Also mark the directories as UWP injectable
        PermissionsHelper.MakeUwpInjectable(RemoteNetAppDataDir);
        PermissionsHelper.MakeUwpInjectable(Path.GetDirectoryName(ScubaDiverDllPath));
        PermissionsHelper.MakeUwpInjectable(Path.GetDirectoryName(InjectableDummyPath));
    }

    private void GetNativeTools(bool is64bit)
    {
        // Decide which injection toolkit to use x32 or x64
        InjectorPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.Injector) + ".exe");
        UnmanagedAdapterPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.UnmanagedAdapterDLL) + ".dll");
        string adapterPdbPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.UnmanagedAdapterDLL) + ".pdb");
        byte[] injectorResource = Resources.Injector;
        byte[] adapterResource = Resources.UnmanagedAdapterDLL;
        byte[] adapterPdbResource = Resources.UnmanagedAdapterDLL_pdb;
        if (is64bit)
        {
            InjectorPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.Injector_x64) + ".exe");
            UnmanagedAdapterPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.UnmanagedAdapterDLL_x64) + ".dll");
            adapterPdbPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.UnmanagedAdapterDLL_x64) + ".pdb");
            injectorResource = Resources.Injector_x64;
            adapterResource = Resources.UnmanagedAdapterDLL_x64;
            adapterPdbResource = Resources.UnmanagedAdapterDLL_x64_pdb;
        }

        // Check if injector or bootstrap resources differ from copies on disk
        OverrideFileIfChanged(InjectorPath, injectorResource);
        OverrideFileIfChanged(UnmanagedAdapterPath, adapterResource);
        OverrideFileIfChanged(adapterPdbPath, adapterPdbResource);
        PermissionsHelper.MakeUwpInjectable(UnmanagedAdapterPath);

        // Check if InjectableDummyPath resources differ from copies on disk
        InjectableDummyPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.InjectableDummy) + ".dll");
        string injectableDummyPdbPath = Path.Combine(RemoteNetAppDataDir, nameof(Resources.InjectableDummy) + ".pdb");
        string injectableDummyRuntimeConfigPath = Path.Combine(RemoteNetAppDataDir,
            nameof(Resources.InjectableDummy) + ".runtimeconfig.json");
        // Write to disk
        OverrideFileIfChanged(InjectableDummyPath, Resources.InjectableDummy);
        OverrideFileIfChanged(injectableDummyPdbPath, Resources.InjectableDummyPdb);
        OverrideFileIfChanged(injectableDummyRuntimeConfigPath, Resources.InjectableDummy_runtimeconfig);

        // Change permissions
        PermissionsHelper.MakeUwpInjectable(InjectableDummyPath);
        PermissionsHelper.MakeUwpInjectable(injectableDummyPdbPath);
        PermissionsHelper.MakeUwpInjectable(injectableDummyRuntimeConfigPath);
    }

    private static void OverrideFileIfChanged(string path, byte[] data)
    {
        string newDataHash = HashUtils.BufferSHA256(data);
        string existingDataHash = File.Exists(path) ? HashUtils.FileSHA256(path) : String.Empty;
        if (newDataHash != existingDataHash)
        {
            File.WriteAllBytes(path, data);
        }
    }

    /// <summary>
    /// True for "net6.0-windows", "net7.0-windows", ... "net10.0-windows" and anything newer.
    /// (Previously a hard-coded list that stopped at .NET 9, so .NET 10 targets got the .NET Core 3.x diver.)
    /// </summary>
    internal static bool IsNet6OrUp(string targetDotNetVer)
    {
        if (string.IsNullOrEmpty(targetDotNetVer) || !targetDotNetVer.StartsWith("net") || !targetDotNetVer.EndsWith(".0-windows"))
            return false;
        string major = targetDotNetVer.Substring("net".Length, targetDotNetVer.Length - "net".Length - ".0-windows".Length);
        return int.TryParse(major, out int majorVersion) && majorVersion >= 6;
    }

    private void GetScubaDiver(bool is64Bit, string targetDotNetVer)
    {
        bool isNetCore = targetDotNetVer != "net451";
        bool isNet5 = targetDotNetVer == "net5.0-windows";
        bool isNet6orUp = IsNet6OrUp(targetDotNetVer);
        bool isNative = targetDotNetVer == "native";


        // Unzip scuba diver and dependencies into their own directory
        string targetDiver = "ScubaDiver_NetFramework";
        if (isNetCore)
            targetDiver = "ScubaDiver_NetCore";
        if (isNet5)
            targetDiver = "ScubaDiver_Net5";
        if (isNet6orUp || isNative)
            targetDiver = is64Bit ? "ScubaDiver_Net6_x64" : "ScubaDiver_Net6_x86";

        // Dumping Scuba Diver
        var scubaDestDirInfo = new DirectoryInfo(Path.Combine(RemoteNetAppDataDir, targetDiver));
        if (!scubaDestDirInfo.Exists)
        {
            scubaDestDirInfo.Create();
        }
        DumpZip(Resources.ScubaDivers, scubaDestDirInfo, targetDiver);

        // Look for the specific scuba diver according to the target's .NET version
        var matches = scubaDestDirInfo.EnumerateFiles().Where(scubaFile => scubaFile.Name.EndsWith($"{targetDiver}.dll"));
        if (matches.Count() != 1)
        {
            // Check if the DLL is missing from the embedded resource (common build issue)
            var allFilesInDir = scubaDestDirInfo.EnumerateFiles();
            var dllFiles = allFilesInDir.Where(f => f.Name.EndsWith(".dll")).ToList();

            if (dllFiles.Count == 0)
            {
                throw new Exception(
                    $"CRITICAL BUILD ERROR: ScubaDiver DLL for '{targetDiver}' is missing!\n\n" +
                    $"The embedded ScubaDivers.zip resource does not contain '{targetDiver}.dll'.\n" +
                    $"Only symbol files (.pdb) were found.\n\n" +
                    $"This indicates a problem with the build process:\n" +
                    $"1. The ScubaDiver projects may not have been compiled before RemoteNET\n" +
                    $"2. The post-build script that packages the DLLs into ScubaDivers.zip may have failed\n" +
                    $"3. Verify that RemoteNET\\src\\ScubaDiver\\project_netframework\\ScubaDiver_NetFramework.csproj was built successfully\n\n" +
                    $"Target Framework: {targetDotNetVer}\n" +
                    $"Target Diver Name: {targetDiver}\n" +
                    $"Destination Directory: {scubaDestDirInfo.FullName}\n" +
                    $"Files found:\n" +
                    String.Join("\n", allFilesInDir.Select(f => "  - " + f.Name))
                );
            }

            throw new Exception($"Expected exactly 1 ScubaDiver dll to match '{targetDiver}' but found: " +
                                matches.Count() + "\n" +
                                "Results: \n" +
                                String.Join("\n", allFilesInDir.Select(m => m.FullName)) +
                                "\nTarget Framework Parameter: " +
                                targetDotNetVer
            );
        }

        ScubaDiverDllPath = matches.Single().FullName;
    }

    private void GetLifeboat()
    {
        // Dumping Lifeboat
        var lifeboatDestDirInfo = new DirectoryInfo(Path.Combine(RemoteNetAppDataDir, "Lifeboat"));
        if (!lifeboatDestDirInfo.Exists)
        {
            lifeboatDestDirInfo.Create();
        }
        DumpZip(Resources.Lifeboat, lifeboatDestDirInfo);
        LifeboatExePath = Path.Combine(lifeboatDestDirInfo.FullName, "Lifeboat.exe");
    }

    /// <summary>
    /// Writes the files of a zip that aren't in the folder yet, or differ. Usually none are, so nothing touches the disk.
    /// Other programs wait for this, and writing hundreds of files can take long when a virus scanner looks at each.
    /// </summary>
    private static void DumpZip(byte[] zip, DirectoryInfo destination, string subFolderInZip = null)
    {
        using ZipArchive archive = new(new MemoryStream(zip));
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string folder = Path.GetDirectoryName(entry.FullName);
            if (entry.Name.Length == 0 || !string.Equals(folder, subFolderInZip ?? "", StringComparison.OrdinalIgnoreCase))
                continue;
            string path = Path.Combine(destination.FullName, entry.Name);
            FileInfo existing = new(path);
            bool sameSize = existing.Exists && existing.Length == entry.Length;
            using MemoryStream content = new((int)entry.Length);
            using (Stream packed = entry.Open())
                packed.CopyTo(content);
            byte[] bytes = content.ToArray();
            if (sameSize && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                continue;

            // Fails when a program uses the old file. Then the next folder is tried
            File.Delete(path);
            File.WriteAllBytes(path, bytes);
            // So that Store apps can load it
            PermissionsHelper.MakeUwpInjectable(path);
        }
    }

    public static InjectionToolKit GetKit(Process target, string targetDotNetVer)
    {
        // Programs that connect at the same moment share these files. Without this, one could inject a file that another is replacing
        using Mutex unpacking = new(false, @"Local\RemoteNET.InjectionToolKit");
        bool owned = false;
        try
        {
            try
            {
                owned = unpacking.WaitOne(TimeSpan.FromSeconds(15));
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            return UnpackKit(target, targetDotNetVer);
        }
        finally
        {
            if (owned)
                unpacking.ReleaseMutex();
        }
    }

    private static readonly Lazy<string> _version = new(() =>
    {
        byte[][] files =
        {
            Resources.ScubaDivers,
            Resources.Lifeboat,
            Resources.Injector,
            Resources.Injector_x64,
            Resources.UnmanagedAdapterDLL,
            Resources.UnmanagedAdapterDLL_x64,
            Resources.InjectableDummy,
        };
        return HashUtils.BufferSHA256(files.SelectMany(f => System.Text.Encoding.ASCII.GetBytes(HashUtils.BufferSHA256(f))).ToArray()).Substring(0, 8).ToLowerInvariant();
    });

    /// <summary>Files of versions that nobody connected with for two weeks, unless a program still has them loaded</summary>
    private static void DeleteUnused(string root)
    {
        if (!Directory.Exists(root))
            return;
        foreach (string folder in Directory.GetDirectories(root, "v-*"))
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < TimeSpan.FromDays(14))
                continue;
            try
            {
                foreach (string file in Directory.GetFiles(folder, "*.dll", SearchOption.AllDirectories))
                    new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use
            }
        }
    }

    private static InjectionToolKit UnpackKit(Process target, string targetDotNetVer)
    {
        // Creating directory to dump the toolkit into: %localappdata%\RemoteNET\v-<version>
        // Each version has its own. Otherwise one could replace the files that another is about to inject
        string locaAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string assemblyName = typeof(ManagedRemoteApp).Assembly.GetName().Name;
        string baseToolKitDir = Path.Combine(locaAppData, assemblyName, "v-" + _version.Value);
        if (!Directory.Exists(baseToolKitDir))
            DeleteUnused(Path.Combine(locaAppData, assemblyName));

        for (int i = 0; i < 10; i++)
        {
            string toolKitDir = baseToolKitDir + (i == 0 ? String.Empty : $"_{i}");

            var remoteNetAppDataDirInfo = new DirectoryInfo(toolKitDir);
            if (!remoteNetAppDataDirInfo.Exists)
                remoteNetAppDataDirInfo.Create();

            try
            {
                InjectionToolKit kit = new(toolKitDir, target.Is64Bit(), targetDotNetVer);
                Directory.SetLastWriteTimeUtc(toolKitDir, DateTime.UtcNow);
                return kit;
            }
            catch (IOException)
            {
                // Already in use by another process, but we just try again with a different directory name.
            }
            catch (UnauthorizedAccessException)
            {
                // Already in use by another process, but we just try again with a different directory name.
            }
        }

        throw new IOException($"Failed to create RemoteNET AppData directory after 10 attempts: {baseToolKitDir}");
    }
}