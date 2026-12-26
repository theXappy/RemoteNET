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

        protected static object? Plain(ValueInfo info) => RemoteInspector.FromValue(info);
        protected static ValueInfo V(object? value) => RemoteInspector.ToValue(value);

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

        private ValueInfo Find(string type, string member, string value)
        {
            var found = Net.FindObjects($"{Ns}.{type}", hold: true).Items;
            var members = Net.ReadMembers(found, new[] { member }).Results;
            return found[members.FindIndex(m => Equals(Plain(m.Members[0].Value), value))];
        }

        private object? Read(ValueInfo target, string member)
        {
            MemberValue value = Net.ReadMembers(new[] { target }, new[] { member }).Results[0].Members[0];
            Assert.That(value.Error, Is.Null);
            return Plain(value.Value);
        }

        [Test]
        public void FindsObjectsAndCounts()
        {
            var found = Net.FindObjects($"{Ns}.*", limit: 3);
            Assert.That(found.Items, Has.Count.EqualTo(3));
            Assert.That(found.CountsByType[$"{Ns}.Customer"], Is.EqualTo(3));
            Assert.That(found.CountsByType[$"{Ns}.Order"], Is.EqualTo(2));
            Assert.That(found.Total, Is.GreaterThanOrEqualTo(12));
        }

        [Test]
        public void ReadsMembersWithoutRunningGetters()
        {
            ValueInfo alice = Find("Customer", "Name", "Alice Cohen");
            var members = Net.ReadMembers(new[] { alice }).Results[0].Members.ToDictionary(m => m.Name);
            Assert.That(Plain(members["Email"].Value), Is.EqualTo("alice@example.com"));
            Assert.That(Plain(members["Tier"].Value), Is.EqualTo("Gold"));
            Assert.That(members["_orders"].Value.Count, Is.EqualTo(1));
            Assert.That(members["OrderCount"].Error, Is.EqualTo("getter-not-run"));

            var withGetters = Net.ReadMembers(new[] { alice }, new[] { "OrderCount", "_orders._size", "Nope" }, runGetters: true).Results[0].Members;
            Assert.That(Plain(withGetters[0].Value), Is.EqualTo(1));
            Assert.That(Plain(withGetters[1].Value), Is.EqualTo(1));
            Assert.That(withGetters[2].Error, Does.Contain("Nope"));
        }

        [Test]
        public void ReadsPrivateStaticsAndPagesThroughCollections()
        {
            ValueInfo products = Net.ReadMembers(new[] { RemoteInspector.ToType($"{Ns}.ShopState") }, new[] { "Products" }).Results[0].Members[0].Value;
            Assert.That(products.Count, Is.EqualTo(4));
            var page = Net.ReadItems(products, offset: 1, count: 2);
            Assert.That((page.Total, page.HasMore, page.Items.Count), Is.EqualTo(((int?)4, true, 2)));
            Assert.That(Read(page.Items[0], "Sku"), Is.EqualTo("MS-002"));
        }

        [Test]
        public void WritesMembersWithConversion()
        {
            ValueInfo cable = Find("Product", "Sku", "CB-004");
            Net.WriteMember(cable, "UnitPrice", V(41));
            Assert.That(Read(cable, "UnitPrice"), Is.EqualTo(41m));
            Net.WriteMember(cable, "UnitPrice", V(39.90m));
            Assert.That(() => Net.WriteMember(cable, "Stock", V(1.5)), Throws.TypeOf<RemoteException>().With.Message.Contains("whole number"));

            ValueInfo bob = Find("Customer", "Name", "Bob Levi");
            Net.WriteMember(bob, "Tier", V("Silver"));
            Assert.That(Read(bob, "Tier"), Is.EqualTo("Silver"));
            Net.WriteMember(bob, "Tier", V("Basic"));
        }

        [TestCase("")]
        [TestCase("a \"quoted\" word, \\ and a\nnew line")]
        [TestCase("שלום 🎉")]
        public void TextSurvivesTheRoundTrip(string text)
        {
            ValueInfo order = Find("Customer", "Name", "Carmel Mizrahi");
            string before = (string)Read(order, "Email")!;
            Net.WriteMember(order, "Email", V(text));
            Assert.That(Read(order, "Email"), Is.EqualTo(text));
            Net.WriteMember(order, "Email", V(before));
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
        private RemoteInspector Native => Session.Native;

        private List<ValueInfo> Find(string type) => Native.FindObjects("MsvcShop*!" + type, hold: true).Items;

        private ulong AddressOf(string type, int index) => Target.StdoutLines.Select(l => l.Trim().Split(' '))
            .Where(p => p.Length == 3 && p[0] == "OBJ" && p[1] == type).Select(p => Convert.ToUInt64(p[2], 16)).ElementAt(index);

        [Test]
        public void FindsExactlyTheLiveObjects()
        {
            Assert.That(Find("Shop::Customer").Select(o => o.Address), Is.EquivalentTo(Enumerable.Range(0, 3).Select(i => AddressOf("Shop::Customer", i))));
            Assert.That(Find("Shop::DigitalProduct"), Has.Count.EqualTo(2));
        }

        [Test]
        public void ListsBaseClasses()
        {
            Assert.That(Native.GetType("Shop::DigitalProduct", "MsvcShop.exe").BaseTypes, Is.EqualTo(new[] { "Shop::Product", "Shop::Entity" }));
        }
    }
}
