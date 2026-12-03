using System.Diagnostics;
using RemoteNET.Access;

namespace RemoteNET.RegressionTests
{
    internal static class Connector
    {
        /// <summary>
        /// RemoteAppFactory.Connect with a retry for one known race: Connect gives the injector up to
        /// 5 seconds and then tries to register once. If the diver isn't listening yet, the connection
        /// is refused and Connect throws, even though the diver comes up a moment later (seen on slow CI
        /// runs). Retrying makes Connect find the now-running diver and just register with it.
        /// </summary>
        public static RemoteApp Connect(Process target, RuntimeType runtime)
        {
            const int attempts = 4;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return RemoteAppFactory.Connect(target, runtime);
                }
                catch (Exception ex) when (attempt < attempts &&
                                           !target.HasExited &&
                                           ex.Message.StartsWith("Registering our current app as a client in the Diver failed"))
                {
                    TestContext.Progress.WriteLine(
                        $"[{nameof(Connector)}] Attempt {attempt} couldn't register with the diver yet (known startup race), retrying in 3s.");
                    Thread.Sleep(TimeSpan.FromSeconds(3));
                }
            }
        }
    }
}
