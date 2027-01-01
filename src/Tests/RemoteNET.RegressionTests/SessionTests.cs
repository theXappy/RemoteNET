using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using RemoteNET.Access;
using RemoteNET.Common;
using RemoteNET.Internal.Extensions;
using ScubaDiver.API;
using ScubaDiver.API.Exceptions;
using ScubaDiver.API.Hooking;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Utils;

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

        protected static object? Plain(ObjectOrRemoteAddress value) => value.IsNull ? null : PrimitivesEncoder.Decode(value);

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

        private RemoteObject Find(string type, string member, string value)
        {
            var found = Net.GetRemoteObjects($"{Ns}.{type}");
            var members = Net.ReadMembers(found, new[] { member }).ToList();
            return found[members.FindIndex(m => Equals(Plain(m.Members[0].Value), value))];
        }

        private object? Read(RemoteObject target, string member)
        {
            MemberValue value = Net.ReadMembers(new[] { target }, new[] { member })[0].Members[0];
            Assert.That(value.Error, Is.Null);
            return Plain(value.Value);
        }

        [Test]
        public async Task AnObjectNeedsOneUnpinForEachPin()
        {
            DiverCommunicator diver = Net.Communicator;
            CandidateObject product = Net.QueryInstances($"{Ns}.Product").First();
            ulong address = diver.DumpObject(product.Address, product.TypeFullName, pinObject: true, product.HashCode).PinnedAddress;
            Assert.That(diver.DumpObject(address, product.TypeFullName, pinObject: true).PinnedAddress, Is.EqualTo(address));

            // Another client comes and goes
            (await LocalTargetSession.ConnectAsync(Target.Process)).Dispose();

            Assert.That(diver.UnpinObject(address), Is.True);
            Assert.That(diver.UnpinObject(address), Is.True);
            Assert.That(() => diver.UnpinObject(address), Throws.TypeOf<RemoteException>());
        }

        [Test]
        public void FindsObjectsAndCounts()
        {
            var found = Net.GetRemoteObjects($"{Ns}.*", out int total, limit: 3);
            Assert.That(found, Has.Count.EqualTo(3));
            Assert.That(total, Is.GreaterThanOrEqualTo(12));
            Assert.That(Net.CountInstances($"{Ns}.Customer"), Is.EqualTo(3));
            Assert.That(Net.CountInstances($"{Ns}.Order"), Is.EqualTo(2));
        }

        [Test]
        public void ReadsMembersWithoutRunningGetters()
        {
            RemoteObject alice = Find("Customer", "Name", "Alice Cohen");
            var members = Net.ReadMembers(new[] { alice })[0].Members.ToDictionary(m => m.Name);
            Assert.That(Plain(members["Email"].Value), Is.EqualTo("alice@example.com"));
            Assert.That(Plain(members["Tier"].Value), Is.EqualTo("Gold"));
            Assert.That(members["_orders"].Value.Count, Is.EqualTo(1));
            Assert.That(members["OrderCount"].Error, Is.EqualTo("getter-not-run"));

            var withGetters = Net.ReadMembers(new[] { alice }, new[] { "OrderCount", "_orders._size", "Nope" }, runGetters: true)[0].Members;
            Assert.That(Plain(withGetters[0].Value), Is.EqualTo(1));
            Assert.That(Plain(withGetters[1].Value), Is.EqualTo(1));
            Assert.That(withGetters[2].Error, Does.Contain("Nope"));
        }

        [Test]
        public void MembersAndItemsStayPinned()
        {
            ObjectOrRemoteAddress products = Net.ReadStaticMembers($"{Ns}.ShopState", members: new[] { "Products" }).Members[0].Value;
            ObjectOrRemoteAddress first = Net.ReadItems(Net.GetRemoteObject(products), count: 1).Items.Single();
            CollectInTarget();
            RemoteObject keyboard = Net.GetRemoteObject(first);
            Assert.That(Read(keyboard, "Sku"), Is.EqualTo("KB-001"));
            Assert.That(Find("Product", "Sku", "KB-001").RemoteToken, Is.EqualTo(first.RemoteAddress));
            GC.KeepAlive(keyboard);
        }

        [Test]
        public void ReadsPrivateStaticsAndPagesThroughCollections()
        {
            ObjectOrRemoteAddress products = Net.ReadStaticMembers($"{Ns}.ShopState", members: new[] { "Products" }).Members[0].Value;
            Assert.That(products.Count, Is.EqualTo(4));
            var page = Net.ReadItems(Net.GetRemoteObject(products), offset: 1, count: 2);
            Assert.That((page.Total, page.HasMore, page.Items.Count), Is.EqualTo(((int?)4, true, 2)));
            Assert.That(Read(Net.GetRemoteObject(page.Items[0]), "Sku"), Is.EqualTo("MS-002"));
        }

        private void CollectInTarget() => Net.GetRemoteType("System.GC").GetMethod("Collect", Type.EmptyTypes)!.Invoke(null, Array.Empty<object>());

        [Test]
        public void AnObjectStaysPinnedUntilItsLastProxyIsReleased()
        {
            RemoteObject first = Net.GetRemoteObjects($"{Ns}.Product", limit: 1).Single();
            RemoteObject second = Net.GetRemoteObjects($"{Ns}.Product", limit: 1).Single();
            Assert.That(second.RemoteToken, Is.EqualTo(first.RemoteToken));
            // Arguments are found by their address, which only works for pinned objects
            MethodInfo equals = Net.GetRemoteType("System.Object").GetMethod("ReferenceEquals")!;
            object Use() => equals.Invoke(null, new object[] { second, second })!;

            first.Release();
            first.Release();
            Thread.Sleep(2000); // The diver is told about a second later
            CollectInTarget();
            Assert.That(Use(), Is.EqualTo(true));

            second.Release();
            Thread.Sleep(2000);
            Assert.That(() => Use(), Throws.Exception);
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

        [Test]
        public void TheDiverUnpinsCallbackArguments()
        {
            RemoteObject service = Net.GetRemoteObject(Net.QueryInstances($"{Ns}.ShopService").First());
            MethodInfo findProduct = service.GetRemoteType().GetMethod("FindProduct")!;
            RemoteObject? kept = null;
            LocalHookCallback callback = (HookContext context, ObjectOrRemoteAddress instance, ObjectOrRemoteAddress[] args, ref ObjectOrRemoteAddress result) =>
            {
                kept = Net.GetRemoteObject(result);
                // The call returns null instead, so only the callback gets the product
                context.skipOriginal = true;
                result = ObjectOrRemoteAddress.Null;
            };
            Net.Communicator.HookMethod(findProduct, HarmonyPatchPosition.Postfix, callback, findProduct.GetParameters().Select(p => p.ParameterType.FullName!).ToList());
            try
            {
                service.Dynamify().FindProduct("KB-001");
            }
            finally
            {
                Net.Communicator.UnhookMethod(callback);
            }

            // One pin each, of their RemoteObjects. The callback ignored the service and kept the product
            AssertOnePin(service);
            AssertOnePin(kept!);

            void AssertOnePin(RemoteObject o)
            {
                Assert.That(Net.Communicator.UnpinObject(o.RemoteToken), Is.True);
                Assert.That(() => Net.Communicator.UnpinObject(o.RemoteToken), Throws.TypeOf<RemoteException>());
                GC.KeepAlive((service, kept));
            }
        }

        [Test]
        public void ResultsAreUnpinnedWithTheirRemoteObjects()
        {
            DiverCommunicator diver = Net.Communicator;
            ObjectOrRemoteAddress created = diver.CreateObject($"{Ns}.Product", new object[] { "T-9", "Test", 5m, 7 }.Select(ObjectOrRemoteAddress.FromObj).ToArray()).ReturnedObjectOrAddress!;
            Assert.That(created.IsPinned, Is.True);
            UseTwice();
            Assert.That(created.IsPinned, Is.False, "Its RemoteObject took the pin over");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(2000); // The diver is told about a second later
            Assert.That(() => diver.UnpinObject(created.RemoteAddress), Throws.TypeOf<RemoteException>(), "Nothing is left to unpin");

            [MethodImpl(MethodImplOptions.NoInlining)]
            void UseTwice()
            {
                dynamic first = Net.GetRemoteObject(created).Dynamify(), second = Net.GetRemoteObject(created).Dynamify();
                Assert.That((string)first.Sku, Is.EqualTo((string)second.Sku));
            }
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
