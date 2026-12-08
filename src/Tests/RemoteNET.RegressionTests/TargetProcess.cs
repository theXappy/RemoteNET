using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using RemoteNET.Internal.Extensions;

namespace RemoteNET.RegressionTests
{
    /// <summary>
    /// Launches one regression target, waits until it reports it is ready, and kills it on dispose.
    /// </summary>
    public sealed class TargetProcess : IDisposable
    {
        public const string ReadyMarker = "REMOTENET_TARGET_READY";
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

        private readonly ConcurrentQueue<string> _output = new();
        private readonly ManualResetEventSlim _ready = new(false);

        public Process Process { get; }
        public string ExePath { get; }

        /// <summary>Framework RemoteNET detected for the target BEFORE anything was injected into it.</summary>
        public string DetectedFrameworkBeforeInjection { get; }

        private TargetProcess(string exePath)
        {
            ExePath = exePath;
            var psi = new ProcessStartInfo(exePath, "15") // target self-terminates after 15 minutes, just in case
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
            };

            Process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            Process.OutputDataReceived += (_, e) => OnLine("out", e.Data);
            Process.ErrorDataReceived += (_, e) => OnLine("err", e.Data);
            Process.Exited += (_, _) => _ready.Set(); // don't sit out the whole timeout if the target crashes on start
            if (!Process.Start())
                throw new InvalidOperationException($"Failed to start {exePath}");
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();

            if (!_ready.Wait(ReadyTimeout) || Process.HasExited)
            {
                string why = Process.HasExited ? $"exited with code {Process.ExitCode}" : $"did not print {ReadyMarker} within {ReadyTimeout}";
                string output = OutputSoFar;
                Dispose();
                throw new InvalidOperationException($"Target {Path.GetFileName(exePath)} {why}.\nOutput:\n{output}");
            }

            DetectedFrameworkBeforeInjection = Process.GetSupportedTargetFramework();
            TestContext.Progress.WriteLine(
                $"[{nameof(TargetProcess)}] {Path.GetFileName(exePath)} ready, PID={Process.Id}, framework={DetectedFrameworkBeforeInjection}");
        }

        public static TargetProcess Launch(string targetName)
        {
            string exePath = Path.Combine(TargetsDirectory, targetName, targetName + ".exe");
            if (!File.Exists(exePath))
            {
                Assert.Fail($"Regression target not found: {exePath}\n" +
                            "Build the projects under src/Tests/RegressionTargets first " +
                            "(or set REMOTENET_REGRESSION_TARGETS_DIR).");
            }
            return new TargetProcess(exePath);
        }

        public static string TargetsDirectory
        {
            get
            {
                string? fromEnv = Environment.GetEnvironmentVariable("REMOTENET_REGRESSION_TARGETS_DIR");
                if (!string.IsNullOrWhiteSpace(fromEnv))
                    return fromEnv;

                string? fromBuild = typeof(TargetProcess).Assembly
                    .GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(a => a.Key == "RegressionTargetsDir")?.Value;
                return fromBuild ?? throw new InvalidOperationException("RegressionTargetsDir metadata missing from test assembly.");
            }
        }

        public string OutputSoFar => string.Join(Environment.NewLine, _output);

        /// <summary>Sends one command line to the target's STDIN (targets that take commands document them).</summary>
        public void SendLine(string line)
        {
            Process.StandardInput.WriteLine(line);
            Process.StandardInput.Flush();
        }

        /// <summary>Waits until the target prints a STDOUT line equal to <paramref name="expected"/>.</summary>
        public bool WaitForLine(string expected, TimeSpan timeout)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (StdoutLines.Any(l => l.Trim() == expected))
                    return true;
                Thread.Sleep(50);
            }
            return false;
        }

        /// <summary>Lines the target wrote to STDOUT (everything before the ready marker is guaranteed to be here).</summary>
        public IReadOnlyList<string> StdoutLines =>
            _output.Where(l => l.StartsWith("[out] ")).Select(l => l.Substring("[out] ".Length)).ToList();

        private void OnLine(string stream, string? line)
        {
            if (line == null)
                return;
            _output.Enqueue($"[{stream}] {line}");
            if (line.Trim() == ReadyMarker)
                _ready.Set();
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(10_000);
                }
            }
            catch
            {
                // Best effort.
            }
            Process.Dispose();
            // _ready is intentionally not disposed: Exited/OutputDataReceived may still fire on a pool thread.
        }
    }
}
