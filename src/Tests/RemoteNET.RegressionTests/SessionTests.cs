using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RemoteNET.Access;
using RemoteNET.Internal.Extensions;
using ScubaDiver.API;
using ScubaDiver.API.Exceptions;

namespace RemoteNET.RegressionTests
{
    /// <summary>Launches a target and opens a <see cref="TargetSession"/> to it</summary>
    public abstract class SessionFixture
    {
        protected abstract string TargetName { get; }
        protected TargetProcess Target = null!;
        protected TargetSession Session = null!;

        protected virtual async Task<TargetSession> Open(Process target) => await LocalTargetSession.ConnectAsync(target);

        [OneTimeSetUp]
        public async Task Connect()
        {
            Target = TargetProcess.Launch(TargetName);
            try
            {
                Session = await Open(Target.Process);
            }
            catch
            {
                Target.Dispose();
                throw;
            }
        }

        [OneTimeTearDown]
        public virtual void Cleanup()
        {
            Session?.Dispose();
            Target?.Dispose();
        }

        [Test]
        public void KeepsTheDiverRunning()
        {
            using DiverCommunicator stranger = new("127.0.0.1", Session.Main.Communicator.DiverPort);
            Assert.That(stranger.KillDiver(), Is.False, "A diver only stops by itself when it has no clients");
            Assert.That(Session.Main.Communicator.CheckAliveness(), Is.True);
        }

        [Test]
        public void ListensOnThisComputerOnly()
        {
            IPAddress? outside = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (outside == null)
                Assert.Ignore("This computer has no network address");
            using TcpClient client = new();
            Assert.That(() => client.Connect(outside!, (ushort)Target.Process.Id), Throws.InstanceOf<SocketException>());
        }

        [Test]
        public void BadMemoryAddressIsAnErrorAndNotACrash()
        {
            Assert.That(() => Session.Memory.Read(0x10, 8), Throws.InstanceOf<AccessViolationException>());
            Assert.That(Target.Process.HasExited, Is.False);
        }
    }

    public abstract class ManagedSessionTests : SessionFixture
    {
        private const string Ns = "RemoteNET.RegressionTargets.Shop";
        private ManagedRemoteApp Net => Session.Managed;

        [Test]
        public void FindsObjectsAndCounts()
        {
            var found = Net.GetRemoteObjects($"{Ns}.*", out int total, limit: 3);
            Assert.That(found, Has.Count.EqualTo(3));
            Assert.That(total, Is.GreaterThanOrEqualTo(12));
            Assert.That(Net.CountInstances($"{Ns}.Customer"), Is.EqualTo(3));
            Assert.That(Net.CountInstances($"{Ns}.Order"), Is.EqualTo(2));
        }

        private void CollectInTarget() => Net.GetRemoteType("System.GC").GetMethod("Collect", Type.EmptyTypes)!.Invoke(null, Array.Empty<object>());

        [Test]
        public void ObjectsAreUnpinnedWithTheirRemoteObject()
        {
            ulong address = Use();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.That(Use(), Is.EqualTo(address), "Not unpinned yet, so it didn't move");
            GC.Collect();
            Thread.Sleep(2000); // The diver is told about a second later
            Assert.That(() => Net.Communicator.UnpinObject(address), Throws.TypeOf<RemoteException>(), "Nothing is left to unpin");

            [MethodImpl(MethodImplOptions.NoInlining)]
            ulong Use()
            {
                RemoteObject first = Net.GetRemoteObjects($"{Ns}.ShopService").Single();
                Assert.That(Net.GetRemoteObjects($"{Ns}.ShopService").Single(), Is.SameAs(first));
                CollectInTarget();
                Assert.That((object?)first.Dynamify().FindProduct("KB-001"), Is.Not.Null);
                return first.RemoteToken;
            }
        }

        [Test]
        public void FindsTextAsObjects()
        {
            RemoteObject text = Net.GetRemoteObjects("System.String", limit: 5).First();
            Assert.That(text.TypeFullName, Is.EqualTo("System.String"));
            Assert.That(text.ToOora().IsRemoteAddress, Is.True);
        }

        [Test]
        public void FoundObjectsWorkLikeAnyRemoteObject()
        {
            RemoteObject KeyboardOf(IEnumerable<RemoteObject> products) => products.First(p => (string)p.Dynamify().Sku == "KB-001");
            RemoteObject keyboard = KeyboardOf(Net.GetRemoteObjects($"{Ns}.Product"));
            dynamic product = keyboard.Dynamify();
            Assert.That((string)product.Title, Is.EqualTo("Mechanical Keyboard"));
            Assert.That((bool)product.IsInStock(), Is.True);
            Assert.That(keyboard.GetRemoteType().FullName, Is.EqualTo(keyboard.TypeFullName));

            // An object found in bulk is also a normal argument
            RemoteObject order = Net.GetRemoteObjects($"{Ns}.Order").First();
            MethodInfo equals = Net.GetRemoteType("System.Object").GetMethod("ReferenceEquals")!;
            Assert.That(equals.Invoke(null, new object[] { keyboard, KeyboardOf(Net.GetRemoteObjects($"{Ns}.Product")) }), Is.EqualTo(true));
            Assert.That(equals.Invoke(null, new object[] { keyboard, order }), Is.EqualTo(false));
        }
    }

    [TestFixture, Category("Regression"), Category("Net10")]
    public class Net10SessionTests : ManagedSessionTests
    {
        protected override string TargetName => "Net10Shop";
    }

    [TestFixture, Category("Regression"), Category("NetFramework")]
    public class NetFrameworkSessionTests : ManagedSessionTests
    {
        protected override string TargetName => "NetFrameworkShop";
    }

    [TestFixture, Category("Regression"), Category("Msvc")]
    public class MsvcSessionTests : SessionFixture
    {
        protected override string TargetName => "MsvcShop";
        private UnmanagedRemoteApp Native => Session.Native;

        [Test]
        public void StaysNativeWithADotNetRuntimeInside()
        {
            Assert.That(Target.Process.GetSupportedTargetFramework(), Is.EqualTo("native"));
        }

        [Test]
        public void ListsBaseClasses()
        {
            Assert.That(Native.Communicator.DumpType("Shop::DigitalProduct", "MsvcShop.exe").BaseTypes, Is.EqualTo(new[] { "Shop::Product", "Shop::Entity" }));
        }
    }
}
