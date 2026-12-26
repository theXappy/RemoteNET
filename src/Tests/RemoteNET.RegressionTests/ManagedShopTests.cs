using System.Reflection;
using RemoteNET.Access;

namespace RemoteNET.RegressionTests
{
    /// <summary>
    /// Same scenario for every managed target: a small shop app (customers, products, orders) built from
    /// src/Tests/RegressionTargets/Shared/ShopModel.cs. Each derived fixture launches one target, injects
    /// RemoteNET once, and runs every check against that live process.
    /// </summary>
    public abstract class ManagedShopTests
    {
        private const string Ns = "RemoteNET.RegressionTargets.Shop";

        protected abstract string TargetName { get; }
        protected abstract string ExpectedFramework { get; }

        private TargetProcess _target = null!;
        private ManagedRemoteApp _app = null!;

        [OneTimeSetUp]
        public void LaunchAndInject()
        {
            _target = TargetProcess.Launch(TargetName);
            try
            {
                RemoteApp app = Connector.Connect(_target.Process, RuntimeType.Managed);
                Assert.That(app, Is.InstanceOf<ManagedRemoteApp>(), "Connect should return a managed remote app");
                _app = (ManagedRemoteApp)app;
            }
            catch
            {
                TestContext.Progress.WriteLine($"Target output:\n{_target.OutputSoFar}");
                _target.Dispose();
                throw;
            }
        }

        [OneTimeTearDown]
        public void Cleanup()
        {
            try { _app?.Dispose(); } catch { /* target is about to be killed anyway */ }
            _target?.Dispose();
        }

        //
        // Injection
        //

        [Test, Order(1)]
        public void DetectsTargetFramework()
        {
            Assert.That(_target.DetectedFrameworkBeforeInjection, Is.EqualTo(ExpectedFramework));
        }

        [Test, Order(2)]
        public void InjectedDiverIsAlive()
        {
            Assert.That(_target.Process.HasExited, Is.False, "Injection must not crash the target");
            Assert.That(_app.Communicator.CheckAliveness(), Is.True);
        }

        [Test, Order(3)]
        public void ReconnectingReusesTheExistingDiver()
        {
            // A second client connecting to an already injected process must not re-inject.
            // Deliberately NOT disposed: the diver tracks clients by PID, and both connections share ours,
            // so disposing this one would kill the diver for the rest of the fixture.
            RemoteApp second = Connector.Connect(_target.Process, RuntimeType.Managed);
            Assert.That(second.Communicator.CheckAliveness(), Is.True);
            Assert.That(_app.Communicator.CheckAliveness(), Is.True, "The first client must survive a second one connecting");
        }

        //
        // Type system
        //

        [Test]
        public void ListsTheAppTypes()
        {
            List<CandidateType> types = _app.QueryTypes(Ns + ".*").ToList();
            List<string> names = types.Select(t => t.TypeFullName).ToList();

            Assert.That(names, Is.SupersetOf(new[]
            {
                $"{Ns}.Customer",
                $"{Ns}.Product",
                $"{Ns}.Order",
                $"{Ns}.OrderLine",
                $"{Ns}.ShopService",
                $"{Ns}.ShopState",
                $"{Ns}.MembershipTier",
            }), "Types found:\n" + string.Join("\n", names));

            Assert.That(types.Where(t => t.TypeFullName == $"{Ns}.Customer").Select(t => t.Assembly),
                Has.All.EqualTo(TargetName), "Customer should come from the target's own assembly");
        }

        [Test]
        public void ListsBclTypes()
        {
            List<string> names = _app.QueryTypes("System.Text.StringBuilder").Select(t => t.TypeFullName).ToList();
            Assert.That(names, Does.Contain("System.Text.StringBuilder"));
        }

        [Test]
        public void QueryTypesTellsNoMatchFromFailure()
        {
            Assert.That(_app.QueryTypes(Ns + ".NoSuchType").ToList(), Is.Empty);

            TargetProcess target = TargetProcess.Launch(TargetName);
            RemoteApp app;
            try
            {
                app = Connector.Connect(target.Process, RuntimeType.Managed);
                Assert.That(app.QueryTypes(Ns + ".Customer").ToList(), Is.Not.Empty);
            }
            finally
            {
                target.Dispose();
            }

            // The type exists, so an empty list would be a wrong answer
            Assert.That(() => app.QueryTypes(Ns + ".Customer").ToList(), Throws.Exception);
        }

        [Test]
        public void ResolvesRemoteTypeMembers()
        {
            Type customerType = _app.GetRemoteType($"{Ns}.Customer", TargetName);

            Assert.That(customerType, Is.Not.Null);
            Assert.That(customerType.FullName, Is.EqualTo($"{Ns}.Customer"));
            Assert.That(customerType.GetProperties().Select(p => p.Name), Is.SupersetOf(new[] { "Id", "Name", "Email", "Tier", "OrderCount" }));
            Assert.That(customerType.GetMethods().Select(m => m.Name), Does.Contain("DisplayName"));

            Type orderType = _app.GetRemoteType($"{Ns}.Order", TargetName);
            Assert.That(orderType.GetFields().Select(f => f.Name), Does.Contain("OrderNumber"));
            Assert.That(orderType.GetMethods().Select(m => m.Name), Is.SupersetOf(new[] { "Subtotal", "Total", "ItemCount", "AddLine" }));
        }

        //
        // Heap
        //

        [TestCase("Customer", 3)]
        [TestCase("Product", 4)]
        [TestCase("Order", 2)]
        [TestCase("OrderLine", 3)]
        [TestCase("ShopService", 1)]
        public void FindsExactInstanceCounts(string typeName, int expectedCount)
        {
            List<CandidateObject> candidates = _app.QueryInstances($"{Ns}.{typeName}").ToList();
            Assert.That(candidates, Has.Count.EqualTo(expectedCount));
            Assert.That(candidates.Select(c => c.TypeFullName), Has.All.EqualTo($"{Ns}.{typeName}"));
        }

        [Test]
        public void ReadsPropertiesOfEveryCustomer()
        {
            var customers = _app.QueryInstances($"{Ns}.Customer")
                .Select(c => _app.GetRemoteObject(c).Dynamify())
                .Select(d => new { Id = (int)d.Id, Name = (string)d.Name, Email = (string)d.Email, Orders = (int)d.OrderCount })
                .OrderBy(c => c.Id)
                .ToList();

            Assert.That(customers.Select(c => c.Name), Is.EqualTo(new[] { "Alice Cohen", "Bob Levi", "Carmel Mizrahi" }));
            Assert.That(customers.Select(c => c.Email), Is.EqualTo(new[] { "alice@example.com", "bob@example.com", "carmel@example.com" }));
            Assert.That(customers.Select(c => c.Orders), Is.EqualTo(new[] { 1, 0, 1 }));
        }

        [Test]
        public void ReadsPublicFieldAndDecimalResults()
        {
            dynamic order1001 = FindOrder(1001);

            Assert.That((int)order1001.OrderNumber, Is.EqualTo(1001));
            Assert.That((int)order1001.ItemCount(), Is.EqualTo(3));
            Assert.That((decimal)order1001.Subtotal(), Is.EqualTo(608.90m));
            Assert.That((decimal)order1001.Total(10m), Is.EqualTo(548.01m));
        }

        [Test]
        public void FollowsObjectReferences()
        {
            dynamic order1002 = FindOrder(1002);
            dynamic owner = order1002.Customer;
            Assert.That((string)owner.Name, Is.EqualTo("Carmel Mizrahi"));
        }

        [Test]
        public void InvokesMethodsThatReturnRemoteObjects()
        {
            dynamic service = GetSingle("ShopService");

            Assert.That((string)service.StoreName, Is.EqualTo("RemoteNET Regression Shop"));
            dynamic bob = service.FindCustomerByEmail("BOB@example.com");
            Assert.That((string)bob.DisplayName(), Is.EqualTo("Bob Levi <bob@example.com>"));

            dynamic monitor = service.FindProduct("MN-003");
            Assert.That((bool)monitor.IsInStock(), Is.False);
            Assert.That((decimal)service.Revenue(), Is.EqualTo(728.60m));
        }

        [Test]
        public void MutatesRemoteStateAndReadsItBack()
        {
            dynamic service = GetSingle("ShopService");

            int stockAfter = (int)service.Restock("CB-004", 5);
            Assert.That(stockAfter, Is.EqualTo(205));
            Assert.That((int)service.FindProduct("CB-004").Stock, Is.EqualTo(205));

            dynamic order1001 = FindOrder(1001);
            order1001.AppendNote("Leave at the door");
            string notes = (string)order1001.Notes.ToString();
            Assert.That(notes, Does.Contain("Gift wrap").And.Contain("Leave at the door"));
        }

        [Test]
        public void CreatesObjectsInTheTarget()
        {
            RemoteObject sb = _app.Activator.CreateInstance(typeof(System.Text.StringBuilder));
            dynamic dsb = sb.Dynamify();
            dsb.Append("order-");
            dsb.Append("42");
            Assert.That((string)dsb.ToString(), Is.EqualTo("order-42"));
        }

        [Test]
        public void HeldObjectsDontMove()
        {
            // Equal to each other, but different objects
            List<RemoteObject> held = Enumerable.Range(0, 100)
                .Select(_ => _app.Activator.CreateInstance(typeof(Version), 1, 2))
                .ToList();
            List<ulong> addresses = held.Select(o => o.RemoteToken).ToList();
            Assert.That(addresses, Is.Unique);

            Type gc = _app.GetRemoteType("System.GC");
            MethodInfo collect = gc.GetMethods().Single(m => m.Name == "Collect" && m.GetParameters().Length == 0);
            for (int i = 0; i < 3; i++)
                collect.Invoke(null, Array.Empty<object>());

            IEnumerable<ulong> inHeap = _app.QueryInstances("System.Version").Select(c => c.Address);
            Assert.That(inHeap, Is.SupersetOf(addresses));
            Assert.That(held.Select(o => (int)o.Dynamify().Minor), Has.All.EqualTo(2));
        }

        //
        // Helpers
        //

        private dynamic GetSingle(string typeName)
        {
            CandidateObject candidate = _app.QueryInstances($"{Ns}.{typeName}").Single();
            return _app.GetRemoteObject(candidate).Dynamify();
        }

        private dynamic FindOrder(int orderNumber)
        {
            foreach (CandidateObject c in _app.QueryInstances($"{Ns}.Order"))
            {
                dynamic order = _app.GetRemoteObject(c).Dynamify();
                if ((int)order.OrderNumber == orderNumber)
                    return order;
            }
            Assert.Fail($"Order {orderNumber} not found in the remote heap");
            return null!;
        }
    }

    [TestFixture, Category("Regression"), Category("NetFramework")]
    public class NetFrameworkShopTests : ManagedShopTests
    {
        protected override string TargetName => "NetFrameworkShop";
        protected override string ExpectedFramework => "net451"; // RemoteNET's name for "any .NET Framework 4.x"
    }

    [TestFixture, Category("Regression"), Category("Net10")]
    public class Net10ShopTests : ManagedShopTests
    {
        protected override string TargetName => "Net10Shop";
        protected override string ExpectedFramework => "net10.0-windows";
    }
}
