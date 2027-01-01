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
        protected static object? Plain(InvocationResults results) => Plain(results.ReturnedObjectOrAddress!);
        protected static ObjectOrRemoteAddress V(object value) => ObjectOrRemoteAddress.FromObj(value);

        protected static List<CallRecord> Collect(RemoteApp side, int count, params int[] tokens)
        {
            List<CallRecord> calls = new();
            for (int i = 0; i < 20 && calls.Count < count; i++)
                calls.AddRange(side.HookingManager.ReadCalls(tokens, waitMs: 200).Calls);
            return calls;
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

        private RemoteObject Call(RemoteObject target, string method, params object[] args) =>
            Net.GetRemoteObject(Net.Invoke(target, method, args).ReturnedObjectOrAddress!);

        private ObserveTarget Method(string type, string name, params string[] parameters) =>
            new() { TypeFullName = $"{Ns}.{type}", MethodName = name, ParametersTypeFullNames = parameters.ToList() };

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
        public void FoundObjectsSurviveGarbageCollections()
        {
            RemoteObject mouse = Find("Product", "Sku", "MS-002");
            for (int i = 0; i < 3; i++)
                Net.InvokeStatic("System.GC", null, "Collect");
            Assert.That(Read(mouse, "Title"), Is.EqualTo("Wireless Mouse"));
            Assert.That(Find("Product", "Sku", "MS-002").RemoteToken, Is.EqualTo(mouse.RemoteToken));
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

        [Test]
        public void WritesMembersWithConversion()
        {
            RemoteObject cable = Find("Product", "Sku", "CB-004");
            Net.SetMember(cable, "UnitPrice", 41);
            Assert.That(Read(cable, "UnitPrice"), Is.EqualTo(41m));
            Net.SetMember(cable, "UnitPrice", 39.90m);
            Assert.That(() => Net.SetMember(cable, "Stock", 1.5), Throws.TypeOf<RemoteException>().With.Message.Contains("whole number"));

            RemoteObject bob = Find("Customer", "Name", "Bob Levi");
            Net.SetMember(bob, "Tier", "Silver");
            Assert.That(Read(bob, "Tier"), Is.EqualTo("Silver"));
            Net.SetMember(bob, "Tier", "Basic");
        }

        [TestCase("")]
        [TestCase("a \"quoted\" word, \\ and a\nnew line")]
        [TestCase("שלום 🎉")]
        public void TextSurvivesTheRoundTrip(string text)
        {
            RemoteObject order = Find("Customer", "Name", "Carmel Mizrahi");
            string before = (string)Read(order, "Email")!;
            Net.SetMember(order, "Email", text);
            Assert.That(Read(order, "Email"), Is.EqualTo(text));
            Net.SetMember(order, "Email", before);
        }

        [Test]
        public void CallsMethodsAndReportsTheirExceptions()
        {
            RemoteObject service = Net.GetRemoteObjects($"{Ns}.ShopService").Single();
            RemoteObject product = Call(service, "FindProduct", "KB-001");
            Assert.That(Plain(Net.Invoke(product, "IsInStock")), Is.EqualTo(true));

            RemoteObject order = Net.GetRemoteObjects($"{Ns}.Order").First(o => Equals(Read(o, "OrderNumber"), 1001));
            Assert.That(Plain(Net.Invoke(order, "Total", new object[] { 10 })), Is.EqualTo(548.01m));
            Assert.That(() => Net.Invoke(order, "Total", new object[] { 200 }), Throws.TypeOf<RemoteException>().With.Message.Contains("discountPercent"));
            Assert.That(() => Net.Invoke(order, "Total"), Throws.TypeOf<RemoteException>().With.Message.Contains("Overloads: Total(Decimal discountPercent)"));
        }

        [Test]
        public void CreatesObjects()
        {
            RemoteObject created = Net.GetRemoteObject(Net.InvokeStatic($"{Ns}.Product", null, ".ctor", new object[] { "T-1", "Test", 5m, 7 }).ReturnedObjectOrAddress!);
            Net.InvokeStatic("System.GC", null, "Collect");
            Assert.That(Read(created, "Stock"), Is.EqualTo(7), "A result must stay alive until it is released");
        }

        [Test]
        public void ObservesCallsWithArgumentsResultAndTiming()
        {
            RemoteObject service = Net.GetRemoteObjects($"{Ns}.ShopService").Single();
            var results = Net.HookingManager.RecordCalls(new ObserveRequest
            {
                Methods = { Method("ShopService", "FindProduct", "System.String"), Method("Order", "Total", "System.Decimal"), Method("Order", "Nope") },
                Capture = new() { "this" }
            });
            Assert.That(results[0].Error, Is.Null);
            Assert.That(results[2].Error, Is.Not.Null);
            try
            {
                Net.Invoke(service, "Restock", new object[] { "MS-002", 0 });
                CallRecord call = Collect(Net, 1, results[0].Token).Single();
                Assert.That(call.Token, Is.EqualTo(results[0].Token));
                Assert.That(Plain(call.Args[0]), Is.EqualTo("MS-002"));
                Assert.That(call.Returned, Is.True);
                Assert.That(Read(Net.GetRemoteObject(call.Result), "Title"), Is.EqualTo("Wireless Mouse"));
                Assert.That(call.DurationUs, Is.GreaterThanOrEqualTo(0));
                Assert.That(call.ByClient, Is.True);
            }
            finally
            {
                Net.HookingManager.Remove(results.Where(r => r.Error == null).Select(r => r.Token).ToArray());
            }
            int[] twice = Enumerable.Range(0, 2).Select(_ => Net.HookingManager.RecordCalls(new ObserveRequest { Methods = { Method("ShopService", "FindProduct", "System.String") } }).Single().Token).ToArray();
            Net.Invoke(service, "FindProduct", new object[] { "MS-002" });
            List<CallRecord> both = Collect(Net, 2, twice);
            Net.HookingManager.Remove(twice);
            Assert.That(both.Select(c => c.Token), Is.EquivalentTo(twice));
            Assert.That(both.Select(c => c.Returned && c.Depth == 0 && c.DurationUs >= 0), Is.All.True);

            Net.Invoke(service, "FindProduct", new object[] { "MS-002" });
            Assert.That(Net.HookingManager.ReadCalls(twice, waitMs: 300).Calls, Is.Empty, "Unhooked methods must not be recorded");
        }

        [Test]
        public void RulesChangeResultsOnlyWhenTheirConditionHolds()
        {
            RemoteObject cable = Find("Product", "Sku", "CB-004"), monitor = Find("Product", "Sku", "MN-003");
            foreach (string action in new[] { AddRuleRequest.ReplaceResult, AddRuleRequest.Skip })
            {
                int token = Net.HookingManager.AddRule(new AddRuleRequest
                {
                    Method = Method("Product", "IsInStock"),
                    Conditions = { new RuleCondition { Path = "this.Sku", Op = "==", Value = V("MN-003") } },
                    Action = action,
                    Result = V(true)
                });
                Assert.That(Plain(Net.Invoke(monitor, "IsInStock")), Is.EqualTo(true), action);
                Net.HookingManager.Remove(token);
                Assert.That(Plain(Net.Invoke(monitor, "IsInStock")), Is.EqualTo(false), action + " must end when it is removed");
            }
            Assert.That(Plain(Net.Invoke(cable, "IsInStock")), Is.EqualTo(true));
        }

        [Test]
        public void PinnedObjectsKeepTheirAddress()
        {
            RemoteObject mouse = Find("Product", "Sku", "MS-002");
            ulong address = mouse.RemoteToken;
            Net.InvokeStatic("System.GC", null, "Collect");
            Assert.That(Find("Product", "Sku", "MS-002").RemoteToken, Is.EqualTo(address));
            Assert.That(Session.Memory.Read(address, 64), Has.Some.Not.EqualTo(0));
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
        public void CollectedProxiesReleaseTheirObjects()
        {
            const string type = $"{Ns}.Product";
            int before = Net.CountInstances(type);
            CreateAndForget();
            Assert.That(Net.CountInstances(type), Is.GreaterThanOrEqualTo(before + 50), "Pinned while we have proxies or haven't released them");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.That(() =>
            {
                Net.InvokeStatic("System.GC", null, "Collect");
                return Net.CountInstances(type);
            }, Is.LessThan(before + 10).After(10_000, 200));

            [MethodImpl(MethodImplOptions.NoInlining)]
            void CreateAndForget()
            {
                for (int i = 0; i < 50; i++)
                    Net.GetRemoteObject(Net.InvokeStatic(type, null, ".ctor", new object[] { "T-2", "Test", 5m, 7 }).ReturnedObjectOrAddress!);
            }
        }

        [Test]
        public async Task TwoClientsDontDisturbEachOther()
        {
            RemoteObject cable = Find("Product", "Sku", "CB-004"), service = Net.GetRemoteObjects($"{Ns}.ShopService").Single();
            RemoteObject created = Net.GetRemoteObject(Net.InvokeStatic($"{Ns}.Product", null, ".ctor", new object[] { "T-2", "Test", 5m, 7 }).ReturnedObjectOrAddress!);
            ObserveRequest findProduct = new() { Methods = { Method("ShopService", "FindProduct", "System.String") } };
            int rule = Net.HookingManager.AddRule(new AddRuleRequest { Method = Method("Product", "IsInStock"), Action = AddRuleRequest.Skip, Result = V(false) });
            int mine = Net.HookingManager.RecordCalls(findProduct).Single().Token;

            LocalTargetSession other = await LocalTargetSession.ConnectAsync(Target.Process);
            int theirs = other.Managed.HookingManager.RecordCalls(findProduct).Single().Token;
            Net.Invoke(service, "FindProduct", new object[] { "MS-002" });
            Assert.That(Collect(other.Managed, 1, theirs).Single().Token, Is.EqualTo(theirs));
            Assert.That(Collect(Net, 1, mine).Single().Token, Is.EqualTo(mine), "Reading takes only our own calls");
            other.Managed.HookingManager.Remove(theirs);
            other.Managed.GetRemoteObjects($"{Ns}.Product").First(p => p.RemoteToken == created.RemoteToken).Release();
            other.Dispose();

            CollectInTarget();
            Assert.That(Read(created, "Stock"), Is.EqualTo(7), "Our objects stay pinned");
            Assert.That(Plain(Net.Invoke(cable, "IsInStock")), Is.EqualTo(false), "Our rules stay");
            Net.Invoke(service, "FindProduct", new object[] { "MS-002" });
            Assert.That(Collect(Net, 1, mine), Has.Count.EqualTo(1), "Our recordings stay");
            Net.HookingManager.Remove(rule, mine);
            Assert.That(Plain(Net.Invoke(cable, "IsInStock")), Is.EqualTo(true));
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
            ObjectOrRemoteAddress created = diver.CreateObject($"{Ns}.Product", new[] { V("T-9"), V("Test"), V(5m), V(7) }).ReturnedObjectOrAddress!;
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

        /// <summary>An int leaves the upper half of the register undefined</summary>
        private static int Int(InvocationResults results) => (int)(ulong)(UIntPtr)Plain(results)!;

        private IReadOnlyList<RemoteObject> Find(string type) => Native.GetRemoteObjects("MsvcShop*!" + type);

        private ulong AddressOf(string type, int index) => Target.StdoutLines.Select(l => l.Trim().Split(' '))
            .Where(p => p.Length == 3 && p[0] == "OBJ" && p[1] == type).Select(p => Convert.ToUInt64(p[2], 16)).ElementAt(index);

        private ObserveTarget Method(string type, string name)
        {
            var method = Native.Communicator.DumpType(type, "MsvcShop.exe").Methods.First(m => m.Name == name);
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
            Assert.That(Find("Shop::Customer").Select(o => o.RemoteToken), Is.EquivalentTo(Enumerable.Range(0, 3).Select(i => AddressOf("Shop::Customer", i))));
            Assert.That(Find("Shop::DigitalProduct"), Has.Count.EqualTo(2));
        }

        [Test]
        public void CallsReturnIntegersDoublesPointersAndText()
        {
            RemoteObject keyboard = Find("Shop::Product").Single(p => p.RemoteToken == AddressOf("Shop::Product", 0));
            Assert.That(Int(Native.Invoke(keyboard, "GetStock")), Is.EqualTo(12));
            Assert.That(Plain(Native.Invoke(keyboard, "PriceFor", new object[] { 2 })), Is.EqualTo(699.80).Within(0.001));

            ObjectOrRemoteAddress kind = Native.Invoke(keyboard, "Kind").ReturnedObjectOrAddress!;
            ulong text = kind.RemoteAddress != 0 ? kind.RemoteAddress : (ulong)(UIntPtr)Plain(kind)!;
            Assert.That(Encoding.ASCII.GetString(Session.Memory.Read(text, 7)), Is.EqualTo("Product"));

            RemoteObject invoice = Find("Shop::Billing::Invoice").Single(p => p.RemoteToken == AddressOf("Shop::Billing::Invoice", 0));
            Assert.That(Native.Invoke(invoice, "GetCustomer").ReturnedObjectOrAddress!.RemoteAddress, Is.EqualTo(AddressOf("Shop::Customer", 0)));
            Assert.That(Plain(Native.Invoke(invoice, "GetAmount")), Is.EqualTo(608.90).Within(0.001));
        }

        [Test]
        public void ReadsAndWritesMemory()
        {
            ulong keyboard = AddressOf("Shop::Product", 0);
            byte[] bytes = Session.Memory.Read(keyboard, 0x60);
            int offset = Enumerable.Range(0, bytes.Length / 4).Select(i => i * 4).First(o => BitConverter.ToInt32(bytes, o) == 101);
            Session.Memory.Write(keyboard + (ulong)offset, BitConverter.GetBytes(777));
            RemoteObject target = Find("Shop::Product").Single(p => p.RemoteToken == keyboard);
            Assert.That(Int(Native.Invoke(target, "GetId")), Is.EqualTo(777));
            Session.Memory.Write(keyboard + (ulong)offset, BitConverter.GetBytes(101));
        }

        [Test]
        public void TwoObserversOfOneMethodBothSeeTheWholeCall()
        {
            RemoteObject keyboard = Find("Shop::Product").Single(p => p.RemoteToken == AddressOf("Shop::Product", 0));
            int[] tokens = Enumerable.Range(0, 2).Select(_ => Native.HookingManager.RecordCalls(new ObserveRequest { Methods = { Method("Shop::Product", "GetStock") } }).Single().Token).ToArray();
            Native.Invoke(keyboard, "GetStock");
            Native.Invoke(keyboard, "GetStock");
            List<CallRecord> calls = Collect(Native, 4, tokens);
            Native.HookingManager.Remove(tokens);
            Assert.That(calls.Select(c => c.Token), Is.EquivalentTo(tokens.Concat(tokens)));
            Assert.That(calls.Select(c => c.Returned), Is.All.True);
            Assert.That(calls.Select(c => c.DurationUs), Is.All.GreaterThanOrEqualTo(0));
            Assert.That(calls.Select(c => c.Depth), Is.All.Zero);
        }

        [Test]
        public void ObservesFunctionsThatReturnDoubles()
        {
            RemoteObject keyboard = Find("Shop::Product").Single(p => p.RemoteToken == AddressOf("Shop::Product", 0));
            var result = Native.HookingManager.RecordCalls(new ObserveRequest { Methods = { Method("Shop::Product", "PriceFor") } }).Single();
            Assert.That(result.Error, Is.Null);
            Assert.That(Plain(Native.Invoke(keyboard, "PriceFor", new object[] { 3 })), Is.EqualTo(1049.70).Within(0.001), "A hook must not change the result");
            CallRecord call = Collect(Native, 1, result.Token).First();
            Native.HookingManager.Remove(result.Token);
            Assert.That(call.This.RemoteAddress, Is.EqualTo(keyboard.RemoteToken));
            Assert.That(call.Returned, Is.True);
            Assert.That(call.ByClient, Is.True);
            Assert.That(Plain(call.Result), Is.EqualTo(1049.70).Within(0.001));
        }

        [Test]
        public void RulesReplaceIntegersAndDoubles()
        {
            RemoteObject keyboard = Find("Shop::Product").Single(p => p.RemoteToken == AddressOf("Shop::Product", 0));
            int stock = Native.HookingManager.AddRule(new AddRuleRequest { Method = Method("Shop::Product", "GetStock"), Action = AddRuleRequest.Skip, Result = V(99) });
            int price = Native.HookingManager.AddRule(new AddRuleRequest { Method = Method("Shop::Product", "PriceFor"), Action = AddRuleRequest.ReplaceResult, Result = V(1.25) });
            Assert.That(Int(Native.Invoke(keyboard, "GetStock")), Is.EqualTo(99));
            Assert.That(Plain(Native.Invoke(keyboard, "PriceFor", new object[] { 3 })), Is.EqualTo(1.25));
            Native.HookingManager.Remove(stock, price);
            Assert.That(Int(Native.Invoke(keyboard, "GetStock")), Is.EqualTo(12));
        }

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

        [Test]
        public void RefusesFunctionsThatReturnAClassByValue()
        {
            RemoteObject keyboard = Find("Shop::Product").First();
            Assert.That(() => Native.Invoke(keyboard, "Describe"), Throws.TypeOf<RemoteException>());
            Assert.That(Target.Process.HasExited, Is.False);
        }
    }
}
