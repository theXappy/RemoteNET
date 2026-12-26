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

        protected static List<CallRecord> Collect(RemoteInspector side, int count)
        {
            List<CallRecord> calls = new();
            for (int i = 0; i < 20 && calls.Count < count; i++)
                calls.AddRange(side.PollCalls(waitMs: 200).Calls);
            return calls;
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

        private ObserveTarget Method(string type, string name, params string[] parameters) =>
            new() { TypeFullName = $"{Ns}.{type}", MethodName = name, ParametersTypeFullNames = parameters.ToList() };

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
        public void HandlesSurviveGarbageCollections()
        {
            ValueInfo mouse = Find("Product", "Sku", "MS-002");
            for (int i = 0; i < 3; i++)
                Net.Call(RemoteInspector.ToType("System.GC"), "Collect");
            Assert.That(Read(mouse, "Title"), Is.EqualTo("Wireless Mouse"));
            Assert.That(Find("Product", "Sku", "MS-002").Handle, Is.EqualTo(mouse.Handle));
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

        [Test]
        public void CallsMethodsAndReportsTheirExceptions()
        {
            ValueInfo service = Net.FindObjects($"{Ns}.ShopService", hold: true).Items.Single();
            ValueInfo product = Net.Call(service, "FindProduct", new[] { V("KB-001") });
            Assert.That(Plain(Net.Call(product, "IsInStock")), Is.EqualTo(true));

            ValueInfo order = Net.FindObjects($"{Ns}.Order", hold: true).Items.First(o => Equals(Read(o, "OrderNumber"), 1001));
            Assert.That(Plain(Net.Call(order, "Total", new[] { V(10) })), Is.EqualTo(548.01m));
            Assert.That(() => Net.Call(order, "Total", new[] { V(200) }), Throws.TypeOf<RemoteException>().With.Message.Contains("discountPercent"));
            Assert.That(() => Net.Call(order, "Total"), Throws.TypeOf<RemoteException>().With.Message.Contains("Overloads: Total(Decimal discountPercent)"));
        }

        [Test]
        public void CreatesObjects()
        {
            ValueInfo created = Net.Call(RemoteInspector.ToType($"{Ns}.Product"), ".ctor", new[] { V("T-1"), V("Test"), V(5m), V(7) });
            Net.Call(RemoteInspector.ToType("System.GC"), "Collect");
            Assert.That(Read(created, "Stock"), Is.EqualTo(7), "A result must stay alive until it is released");
        }

        [Test]
        public void ObservesCallsWithArgumentsResultAndTiming()
        {
            ValueInfo service = Net.FindObjects($"{Ns}.ShopService", hold: true).Items.Single();
            var results = Net.Observe(new ObserveRequest
            {
                Methods = { Method("ShopService", "FindProduct", "System.String"), Method("Order", "Total", "System.Decimal"), Method("Order", "Nope") },
                Capture = new() { "this" }
            }).Results;
            Assert.That(results[0].Error, Is.Null);
            Assert.That(results[2].Error, Is.Not.Null);
            try
            {
                Net.Call(service, "Restock", new[] { V("MS-002"), V(0) });
                CallRecord call = Collect(Net, 1).Single();
                Assert.That(call.Token, Is.EqualTo(results[0].Token));
                Assert.That(Plain(call.Args[0]), Is.EqualTo("MS-002"));
                Assert.That(call.Returned, Is.True);
                Assert.That(Read(call.Result, "Title"), Is.EqualTo("Wireless Mouse"));
                Assert.That(call.DurationUs, Is.GreaterThanOrEqualTo(0));
                Assert.That(call.CausedBy, Is.EqualTo(Net.SessionId));
            }
            finally
            {
                Net.Unhook(results.Where(r => r.Error == null).Select(r => r.Token).ToArray());
            }
            int[] twice = Enumerable.Range(0, 2).Select(_ => Net.Observe(new ObserveRequest { Methods = { Method("ShopService", "FindProduct", "System.String") } }).Results.Single().Token).ToArray();
            Net.Call(service, "FindProduct", new[] { V("MS-002") });
            List<CallRecord> both = Collect(Net, 2);
            Net.Unhook(twice);
            Assert.That(both.Select(c => c.Token), Is.EquivalentTo(twice));
            Assert.That(both.Select(c => c.Returned && c.Depth == 0 && c.DurationUs >= 0), Is.All.True);

            Net.Call(service, "FindProduct", new[] { V("MS-002") });
            Assert.That(Net.PollCalls(waitMs: 300).Calls, Is.Empty, "Unhooked methods must not be recorded");
        }

        [Test]
        public void RulesChangeResultsOnlyWhenTheirConditionHolds()
        {
            ValueInfo cable = Find("Product", "Sku", "CB-004"), monitor = Find("Product", "Sku", "MN-003");
            foreach (string action in new[] { AddRuleRequest.ReplaceResult, AddRuleRequest.Skip })
            {
                int token = Net.AddRule(new AddRuleRequest
                {
                    Method = Method("Product", "IsInStock"),
                    Conditions = { new RuleCondition { Path = "this.Sku", Op = "==", Value = V("MN-003") } },
                    Action = action,
                    Result = V(true)
                }).Token;
                Assert.That(Plain(Net.Call(monitor, "IsInStock")), Is.EqualTo(true), action);
                Net.Unhook(token);
                Assert.That(Plain(Net.Call(monitor, "IsInStock")), Is.EqualTo(false), action + " must end when it is removed");
            }
            Assert.That(Plain(Net.Call(cable, "IsInStock")), Is.EqualTo(true));
        }

        [Test]
        public void PinnedObjectsKeepTheirAddress()
        {
            ValueInfo mouse = Find("Product", "Sku", "MS-002");
            ValueInfo pinned = Net.Pin(mouse).Single();
            Net.Call(RemoteInspector.ToType("System.GC"), "Collect");
            Assert.That(Net.Pin(mouse).Single().Address, Is.EqualTo(pinned.Address));
            Assert.That(Session.Memory.Read(pinned.Address, 64), Has.Some.Not.EqualTo(0));
        }

        [Test]
        public async Task EndingASessionRemovesItsHooksAndLeavesOthersAlone()
        {
            ValueInfo cable = Find("Product", "Sku", "CB-004");
            RemoteSession second = await RemoteSession.ConnectAsync(Target.Process);
            second.Managed.AddRule(new AddRuleRequest { Method = Method("Product", "IsInStock"), Action = AddRuleRequest.Skip, Result = V(false) });
            Assert.That(Plain(Net.Call(cable, "IsInStock")), Is.EqualTo(false));
            second.Dispose();
            Assert.That(Plain(Net.Call(cable, "IsInStock")), Is.EqualTo(true));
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

        /// <summary>An int leaves the upper half of the register undefined</summary>
        private static int Int(ValueInfo info) => (int)(ulong)(UIntPtr)Plain(info)!;

        private List<ValueInfo> Find(string type) => Native.FindObjects("MsvcShop*!" + type, hold: true).Items;

        private ulong AddressOf(string type, int index) => Target.StdoutLines.Select(l => l.Trim().Split(' '))
            .Where(p => p.Length == 3 && p[0] == "OBJ" && p[1] == type).Select(p => Convert.ToUInt64(p[2], 16)).ElementAt(index);

        private ObserveTarget Method(string type, string name)
        {
            var method = Native.GetType(type, "MsvcShop.exe").Methods.First(m => m.Name == name);
            return new ObserveTarget
            {
                TypeFullName = "MsvcShop.exe!" + type,
                MethodName = name,
                DecoratedName = method.DecoratedName,
                ParametersTypeFullNames = method.Parameters.Select(p => p.FullTypeName).ToList()
            };
        }

        [Test]
        public void FindsExactlyTheLiveObjects()
        {
            Assert.That(Find("Shop::Customer").Select(o => o.Address), Is.EquivalentTo(Enumerable.Range(0, 3).Select(i => AddressOf("Shop::Customer", i))));
            Assert.That(Find("Shop::DigitalProduct"), Has.Count.EqualTo(2));
        }

        [Test]
        public void CallsReturnIntegersDoublesPointersAndText()
        {
            ValueInfo keyboard = Find("Shop::Product").Single(p => p.Address == AddressOf("Shop::Product", 0));
            Assert.That(Int(Native.Call(keyboard, "GetStock")), Is.EqualTo(12));
            Assert.That(Plain(Native.Call(keyboard, "PriceFor", new[] { V(2) })), Is.EqualTo(699.80).Within(0.001));

            ValueInfo kind = Native.Call(keyboard, "Kind");
            ulong text = kind.Address != 0 ? kind.Address : (ulong)(UIntPtr)Plain(kind)!;
            Assert.That(Encoding.ASCII.GetString(Session.Memory.Read(text, 7)), Is.EqualTo("Product"));

            ValueInfo invoice = Find("Shop::Billing::Invoice").Single(p => p.Address == AddressOf("Shop::Billing::Invoice", 0));
            Assert.That(Native.Call(invoice, "GetCustomer").Address, Is.EqualTo(AddressOf("Shop::Customer", 0)));
            Assert.That(Plain(Native.Call(invoice, "GetAmount")), Is.EqualTo(608.90).Within(0.001));
        }

        [Test]
        public void ReadsAndWritesMemory()
        {
            ulong keyboard = AddressOf("Shop::Product", 0);
            byte[] bytes = Session.Memory.Read(keyboard, 0x60);
            int offset = Enumerable.Range(0, bytes.Length / 4).Select(i => i * 4).First(o => BitConverter.ToInt32(bytes, o) == 101);
            Session.Memory.Write(keyboard + (ulong)offset, BitConverter.GetBytes(777));
            ValueInfo target = Find("Shop::Product").Single(p => p.Address == keyboard);
            Assert.That(Int(Native.Call(target, "GetId")), Is.EqualTo(777));
            Session.Memory.Write(keyboard + (ulong)offset, BitConverter.GetBytes(101));
        }

        [Test]
        public void TwoObserversOfOneMethodBothSeeTheWholeCall()
        {
            ValueInfo keyboard = Find("Shop::Product").Single(p => p.Address == AddressOf("Shop::Product", 0));
            int[] tokens = Enumerable.Range(0, 2).Select(_ => Native.Observe(new ObserveRequest { Methods = { Method("Shop::Product", "GetStock") } }).Results.Single().Token).ToArray();
            Native.Call(keyboard, "GetStock");
            Native.Call(keyboard, "GetStock");
            List<CallRecord> calls = Collect(Native, 4);
            Native.Unhook(tokens);
            Assert.That(calls.Select(c => c.Token), Is.EquivalentTo(tokens.Concat(tokens)));
            Assert.That(calls.Select(c => c.Returned), Is.All.True);
            Assert.That(calls.Select(c => c.DurationUs), Is.All.GreaterThanOrEqualTo(0));
            Assert.That(calls.Select(c => c.Depth), Is.All.Zero);
        }

        [Test]
        public void ObservesFunctionsThatReturnDoubles()
        {
            ValueInfo keyboard = Find("Shop::Product").Single(p => p.Address == AddressOf("Shop::Product", 0));
            var result = Native.Observe(new ObserveRequest { Methods = { Method("Shop::Product", "PriceFor") } }).Results.Single();
            Assert.That(result.Error, Is.Null);
            Assert.That(Plain(Native.Call(keyboard, "PriceFor", new[] { V(3) })), Is.EqualTo(1049.70).Within(0.001), "A hook must not change the result");
            CallRecord call = Collect(Native, 1).First();
            Native.Unhook(result.Token);
            Assert.That(call.This.Address, Is.EqualTo(keyboard.Address));
            Assert.That(call.Returned, Is.True);
            Assert.That(call.CausedBy, Is.EqualTo(Native.SessionId));
            Assert.That(Plain(call.Result), Is.EqualTo(1049.70).Within(0.001));
        }

        [Test]
        public void RulesReplaceIntegersAndDoubles()
        {
            ValueInfo keyboard = Find("Shop::Product").Single(p => p.Address == AddressOf("Shop::Product", 0));
            int stock = Native.AddRule(new AddRuleRequest { Method = Method("Shop::Product", "GetStock"), Action = AddRuleRequest.Skip, Result = V(99) }).Token;
            int price = Native.AddRule(new AddRuleRequest { Method = Method("Shop::Product", "PriceFor"), Action = AddRuleRequest.ReplaceResult, Result = V(1.25) }).Token;
            Assert.That(Int(Native.Call(keyboard, "GetStock")), Is.EqualTo(99));
            Assert.That(Plain(Native.Call(keyboard, "PriceFor", new[] { V(3) })), Is.EqualTo(1.25));
            Native.Unhook(stock, price);
            Assert.That(Int(Native.Call(keyboard, "GetStock")), Is.EqualTo(12));
        }

        [Test]
        public void ListsBaseClasses()
        {
            Assert.That(Native.GetType("Shop::DigitalProduct", "MsvcShop.exe").BaseTypes, Is.EqualTo(new[] { "Shop::Product", "Shop::Entity" }));
        }

        [Test]
        public void RefusesFunctionsThatReturnAClassByValue()
        {
            ValueInfo keyboard = Find("Shop::Product").First();
            Assert.That(() => Native.Call(keyboard, "Describe"), Throws.TypeOf<RemoteException>());
            Assert.That(Target.Process.HasExited, Is.False);
        }
    }
}
