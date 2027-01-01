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
    /// <summary>A server on this computer, which clients can't tell from another one</summary>
    internal sealed class ServerHere : IDisposable
    {
        private readonly MachineServer _server;
        public string Key { get; } = ServerKey.Create();
        public int Port => _server.Address.Port;
        public RemoteMachine Machine { get; }

        public const string Host = "127.0.0.7";

        public ServerHere()
        {
            // Divers don't listen at this address unless they are told to, so it stands in for another computer
            _server = new MachineServer(IPAddress.Parse(Host), 0, Key);
            Machine = new RemoteMachine(Host, Port, Key);
        }

        public void Dispose()
        {
            Machine.Dispose();
            _server.Dispose();
        }
    }

    // Everything that sessions can do must also work through a server

    [TestFixture, Category("Regression"), Category("Net10"), Category("Remote")]
    public class RemoteNet10SessionTests : Net10SessionTests
    {
        private ServerHere _server = null!;
        protected override async Task<TargetSession> Open(Process target) => await NetworkTargetSession.ConnectAsync((_server = new ServerHere()).Machine, target.Id);
        public override void Cleanup() { base.Cleanup(); _server?.Dispose(); }
    }

    [TestFixture, Category("Regression"), Category("NetFramework"), Category("Remote")]
    public class RemoteNetFrameworkSessionTests : NetFrameworkSessionTests
    {
        private ServerHere _server = null!;
        protected override async Task<TargetSession> Open(Process target) => await NetworkTargetSession.ConnectAsync((_server = new ServerHere()).Machine, target.Id);
        public override void Cleanup() { base.Cleanup(); _server?.Dispose(); }
    }

    [TestFixture, Category("Regression"), Category("Msvc"), Category("Remote")]
    public class RemoteMsvcSessionTests : MsvcSessionTests
    {
        private ServerHere _server = null!;
        protected override async Task<TargetSession> Open(Process target) => await NetworkTargetSession.ConnectAsync((_server = new ServerHere()).Machine, target.Id);
        public override void Cleanup() { base.Cleanup(); _server?.Dispose(); }

        [Test]
        public void AttachedNativeProgramsStayNative()
        {
            ProcessDetails details = _server.Machine.Inspect(new[] { Target.Process.Id }).Single();
            Assert.That(details.Kind, Is.EqualTo("MSVC C++"));
            Assert.That(details.NativeDiver, Is.EqualTo(DiverState.Alive));
        }
    }

    [TestFixture, Category("Regression"), Category("Net10"), Category("Remote")]
    public class RemoteMachineTests
    {
        private TargetProcess _target = null!;
        private ServerHere _server = null!;

        [OneTimeSetUp]
        public void Start() => (_target, _server) = (TargetProcess.Launch("Net10Shop"), new ServerHere());

        [OneTimeTearDown]
        public void Stop()
        {
            _server?.Dispose();
            _target?.Dispose();
        }

        [Test]
        public void ListsTheSameAsTheLocalLister()
        {
            ProcessInfo here = LocalProcessLister.Instance.List().Single(p => p.Id == _target.Process.Id);
            ProcessInfo there = _server.Machine.List().Single(p => p.Id == _target.Process.Id);
            Assert.That(there, Is.EqualTo(here));
            Assert.That(there.ParentId, Is.EqualTo(Environment.ProcessId));
            // Tests of another checkout may have the same program running
            if (_server.Machine.List().Count(p => p.Name == "Net10Shop") == 1)
            {
                Assert.That(_server.Machine.Find("net10sh").Id, Is.EqualTo(_target.Process.Id));
                Assert.That(_server.Machine.Find("net10shop.exe").Id, Is.EqualTo(_target.Process.Id));
            }
            Assert.That(_server.Machine.Find(_target.Process.Id.ToString()).Name, Is.EqualTo("Net10Shop"));
            Assert.That(() => _server.Machine.Find("no such program"), Throws.ArgumentException);
            Assert.That(_server.Machine.Inspect(new[] { _target.Process.Id }).Single().Kind, Is.EqualTo(".NET 10"));
        }

        [Test]
        public void WrongKeysAndWrongAddressesAreExplained()
        {
            Assert.That(() => new RemoteMachine(ServerHere.Host, _server.Port, ServerKey.Create()),
                Throws.TypeOf<ConnectException>().With.Property("Problem").EqualTo(ConnectProblem.WrongKey));
            Assert.That(() => new RemoteMachine("127.0.0.1", 1, _server.Key),
                Throws.TypeOf<ConnectException>().With.Property("Problem").EqualTo(ConnectProblem.ServerUnreachable));
            using RemoteMachine typed = new(ServerHere.Host, _server.Port, _server.Key.ToLowerInvariant().Replace("-", " "));
        }

        [Test]
        public void CallsAndHooksDontNeedTheServer()
        {
            using ServerHere server = new();
            using RemoteApp app = RemoteAppFactory.Connect(server.Machine, _target.Process.Id.ToString(), RuntimeType.Managed);
            server.Dispose();
            CheckHook(app);
        }

        [Test]
        public void DiversCanBeUsedDirectly()
        {
            using (RemoteAppFactory.Connect(_server.Machine, _target.Process.Id, RuntimeType.Managed)) { }
            int port = (ushort)_target.Process.Id;
            using (RemoteApp app = RemoteAppFactory.ConnectToDiver("127.0.0.1", port, RuntimeType.Managed))
                CheckHook(app);
        }

        private static void CheckHook(RemoteApp app)
        {
            CandidateObject found = app.QueryInstances("*.ShopService", false).First();
            RemoteObject shop = app.GetRemoteObject(found);
            MethodInfo method = shop.GetRemoteType().GetMethods().First(m => m.Name == "Restock");
            int calls = 0;
            DynamifiedHookCallback callback = (HookContext _, dynamic _, dynamic[] _, ref dynamic _) => Interlocked.Increment(ref calls);
            app.HookingManager.HookMethod(method, HarmonyPatchPosition.Prefix, callback, (RemoteObject)null!);
            try
            {
                shop.Dynamify().Restock("KB-001", 1);
                Assert.That(() => Volatile.Read(ref calls), Is.EqualTo(1).After(5000, 50));
            }
            finally
            {
                app.HookingManager.UnhookMethod(method, callback);
            }
        }

        [Test]
        public async Task OnlyFilesOfTheTargetAreShared()
        {
            using NetworkTargetSession session = await NetworkTargetSession.ConnectAsync(_server.Machine, _target.Process.Id);
            string exe = session.GetModules()[0].Path;
            string copy = session.GetFile(exe);
            Assert.That(copy, Is.Not.EqualTo(exe).IgnoreCase);
            Assert.That(File.ReadAllBytes(copy), Is.EqualTo(File.ReadAllBytes(exe)));
            Assert.That(session.GetFile(exe + ".nothing"), Is.Null);
            string other = Path.Combine(Path.GetTempPath(), "remotenet-test.txt");
            File.WriteAllText(other, "private");
            try
            {
                Assert.That(() => session.GetFile(other), Throws.TypeOf<RemoteMachineException>().With.Message.Contains("doesn't belong"));
            }
            finally
            {
                File.Delete(other);
            }
        }

        [Test]
        public async Task ReservesMemoryThroughTheServer()
        {
            using NetworkTargetSession session = await NetworkTargetSession.ConnectAsync(_server.Machine, _target.Process.Id);
            byte[] written = { 1, 2, 3, 4 };
            ulong address = session.Memory.Allocate(written.Length);
            session.Memory.Write(address, written);
            // The same memory, without the server
            using LocalProcessMemory local = new(_target.Process.Id);
            Assert.That(local.Read(address, written.Length), Is.EqualTo(written));
            session.Memory.Free(address);
        }

        [Test]
        public async Task SessionsOutliveTheServer()
        {
            string key = ServerKey.Create();
            using MachineServer server = new(IPAddress.Parse(ServerHere.Host), 0, key);
            using RemoteMachine machine = new(ServerHere.Host, server.Address.Port, key);
            using NetworkTargetSession session = await NetworkTargetSession.ConnectAsync(machine, _target.Process.Id);
            server.Dispose();
            Assert.That(session.Managed.Communicator.CheckAliveness(), Is.True);
            // Memory is read by the server, which says so instead of the session ending
            Assert.That(() => session.Memory.Read(0x10000, new byte[8]),
                Throws.TypeOf<ConnectException>().With.Property("Problem").EqualTo(ConnectProblem.ServerUnreachable));
        }
    }

    [TestFixture, Category("Regression"), Category("Msvc"), Category("Remote")]
    public class ProcessKindTests
    {
        [Test]
        public void DiversOnlyListenElsewhereWhenAsked()
        {
            using TargetProcess target = TargetProcess.Launch("MsvcShop");
            using (RemoteAppFactory.Connect(target.Process, RuntimeType.Unmanaged)) { }
            // Another address of this computer, which doesn't make Windows Firewall ask
            const string address = "127.0.0.7";
            int port = (ushort)target.Process.Id;
            Assert.That(() => RemoteAppFactory.ConnectToDiver(address, port, RuntimeType.Unmanaged), Throws.Exception);

            // This also works for a diver that is there already
            ConnectionConfig config = new() { Strategy = ConnectionStrategy.DllInjection, ListenAddress = IPAddress.Parse(address) };
            using (RemoteAppFactory.Connect(target.Process, RuntimeType.Unmanaged, config)) { }
            using RemoteApp app = RemoteAppFactory.ConnectToDiver(address, port, RuntimeType.Unmanaged);
            Assert.That(app.QueryTypes("*!Shop::Inventory"), Is.Not.Empty);
        }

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
