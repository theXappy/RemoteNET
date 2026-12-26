using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RemoteNET.Access;
using ScubaDiver.API;
using ScubaDiver.API.Exceptions;
using ScubaDiver.API.Interactions;

namespace RemoteNET.RegressionTests
{
    /// <summary>Launches a target and opens a <see cref="RemoteSession"/> to it</summary>
    public abstract class SessionFixture
    {
        protected abstract string TargetName { get; }
        protected TargetProcess Target = null!;
        protected RemoteSession Session = null!;

        protected virtual Task<RemoteSession> Open(Process target) => RemoteSession.ConnectAsync(target);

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
        public void RejectsRequestsWithoutTheToken()
        {
            using DiverCommunicator stranger = new("127.0.0.1", (ushort)Target.Process.Id);
            Assert.That(stranger.CheckAliveness(), Is.True, "Anyone may ask if a diver exists");
            Assert.That(() => stranger.Request<HelloResponse>("hello"), Throws.TypeOf<RemoteException>().With.Message.Contains("Unauthorized"));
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
        private RemoteInspector Net => Session.Managed;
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
        private RemoteInspector Native => Session.Native;

        [Test]
        public void ListsBaseClasses()
        {
            Assert.That(Native.GetType("Shop::DigitalProduct", "MsvcShop.exe").BaseTypes, Is.EqualTo(new[] { "Shop::Product", "Shop::Entity" }));
        }
    }
}
