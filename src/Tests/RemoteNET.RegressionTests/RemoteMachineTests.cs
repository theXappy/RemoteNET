using System.Diagnostics;
using System.Net;
using System.Reflection;
using RemoteNET.Access;
using RemoteNET.Common;
using RemoteNET.Internal;
using RemoteNET.Processes;
using RemoteNET.Server;
using ScubaDiver.API.Hooking;

namespace RemoteNET.RegressionTests
{
    [TestFixture, Category("Regression"), Category("Msvc"), Category("Remote")]
    public class ProcessKindTests
    {
        [Test]
        public void OnlyRealMsvcClassesCount()
        {
            using TargetProcess target = TargetProcess.Launch("MsvcShop");
            Assert.That(LocalProcessLister.Instance.Inspect(new[] { target.Process.Id }).Single().Kind, Is.EqualTo("MSVC C++"));
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            // Plain C, made with the same compiler
            Assert.That(MsvcClasses.AreIn(Path.Combine(system, "where.exe")), Is.False);
            Assert.That(MsvcClasses.AreIn(Path.Combine(system, "kernel32.dll")), Is.False);
        }

        [Test]
        public void ShowsWhatIsRunningHere()
        {
            IReadOnlyList<ProcessInfo> all = LocalProcessLister.Instance.List();
            Stopwatch watch = Stopwatch.StartNew();
            var kinds = LocalProcessLister.Instance.Inspect(all.Where(p => !p.IsSnapshot).Select(p => p.Id).ToList()).ToDictionary(d => d.Id);
            TestContext.Out.WriteLine($"{all.Count} processes in {watch.Elapsed.TotalSeconds:0.0} s");
            foreach (var group in all.Where(p => kinds.ContainsKey(p.Id)).GroupBy(p => kinds[p.Id].Kind))
                TestContext.Out.WriteLine($"{group.Key}: {string.Join(", ", group.Select(p => p.Name).Distinct())}");
            Assert.That(kinds, Is.Not.Empty);
        }
    }
}
