using System;
using System.Diagnostics;
using System.Threading;
using RemoteNET.RegressionTargets.Shop;

namespace RemoteNET.RegressionTargets
{
    public static class ShopProgram
    {
        // The test harness waits for this exact line on STDOUT before trying to inject.
        public const string ReadyMarker = "REMOTENET_TARGET_READY";

        public static int Main(string[] args)
        {
            // Safety net so a crashed test run never leaves this process behind on a CI machine.
            int maxLifetimeMinutes = 15;
            if (args.Length > 0 && int.TryParse(args[0], out int parsed) && parsed > 0)
                maxLifetimeMinutes = parsed;

            ShopState.Build();

            Console.WriteLine("CLR version: " + Environment.Version + ", 64-bit: " + Environment.Is64BitProcess);
            Console.WriteLine("PID: " + Process.GetCurrentProcess().Id);
            Console.WriteLine("Store: " + ShopState.Service.StoreName +
                              ", customers=" + ShopState.Service.CustomerCount +
                              ", products=" + ShopState.Service.ProductCount +
                              ", orders=" + ShopState.Service.OrderCount);
            Console.WriteLine(ReadyMarker);
            Console.Out.Flush();

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromMinutes(maxLifetimeMinutes))
            {
                Thread.Sleep(250);
            }

            GC.KeepAlive(ShopState.Service);
            return 0;
        }
    }
}
