using System.Reflection;
using RemoteNET.Access;

namespace RemoteNET.RegressionTests
{
    /// <summary>
    /// Native target: an MSVC C++ app built with RTTI (src/Tests/RegressionTargets/MsvcShop/main.cpp).
    /// RemoteNET hosts a .NET runtime inside it, injects the diver, and discovers types from RTTI.
    /// </summary>
    [TestFixture, Category("Regression"), Category("Msvc")]
    public class MsvcShopTests
    {
        private const string TargetName = "MsvcShop";
        private const string ModuleFilter = "MsvcShop*"; // module name may or may not carry the ".exe"

        private TargetProcess _target = null!;
        private UnmanagedRemoteApp _app = null!;

        [OneTimeSetUp]
        public void LaunchAndInject()
        {
            _target = TargetProcess.Launch(TargetName);
            try
            {
                RemoteApp app = RemoteAppFactory.Connect(_target.Process, RuntimeType.Unmanaged);
                Assert.That(app, Is.InstanceOf<UnmanagedRemoteApp>(), "Connect should return an unmanaged remote app");
                _app = (UnmanagedRemoteApp)app;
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
        public void DetectsNativeTarget()
        {
            Assert.That(_target.DetectedFrameworkBeforeInjection, Is.EqualTo("native"));
        }

        [Test, Order(2)]
        public void InjectedDiverIsAlive()
        {
            Assert.That(_target.Process.HasExited, Is.False, "Injection must not crash the target");
            Assert.That(_app.Communicator.CheckAliveness(), Is.True);
        }

        //
        // Type system (RTTI)
        //

        [Test]
        public void ListsRttiTypesOfTheApp()
        {
            List<CandidateType> types = _app.QueryTypes($"{ModuleFilter}!Shop::*").ToList();
            List<string> names = types.Select(t => StripModule(t.TypeFullName)).Distinct().ToList();

            Assert.That(names, Is.SupersetOf(new[]
            {
                "Shop::Customer",
                "Shop::Product",
                "Shop::DigitalProduct",
                "Shop::Billing::Invoice", // nested namespace
                "Shop::Inventory",        // polymorphic class outside the Entity hierarchy
            }), "Types found:\n" + string.Join("\n", types.Select(t => $"{t.Assembly} | {t.TypeFullName}")));

            Assert.That(types.Select(t => t.Assembly), Has.All.StartWith(TargetName).IgnoreCase,
                "Module filter should restrict results to the target executable");
        }

        [Test]
        public void DoesNotTreatNamespacesAsClasses()
        {
            List<string> names = _app.QueryTypes($"{ModuleFilter}!*").Select(t => StripModule(t.TypeFullName)).ToList();
            Assert.That(names, Has.None.EqualTo("Shop"));
            Assert.That(names, Has.None.EqualTo("Shop::Billing"));
        }

        //
        // Heap (vftable scan)
        //

        [TestCase("Shop::Customer", 3)]
        [TestCase("Shop::Product", 3)]          // exact type only, the 2 DigitalProducts are counted separately
        [TestCase("Shop::DigitalProduct", 2)]
        [TestCase("Shop::Billing::Invoice", 2)]
        [TestCase("Shop::Inventory", 1)]
        public void FindsExactInstanceCounts(string typeName, int expectedCount)
        {
            List<CandidateObject> candidates = _app.QueryInstances($"{ModuleFilter}!{typeName}").ToList();
            List<ulong> distinctAddresses = candidates.Select(c => c.Address).Distinct().ToList();

            Assert.That(distinctAddresses, Has.Count.EqualTo(expectedCount),
                "Candidates:\n" + string.Join("\n", candidates.Select(c => $"0x{c.Address:X16} {c.TypeFullName}")));
            Assert.That(candidates.Select(c => StripModule(c.TypeFullName)), Has.All.EqualTo(typeName));
        }

        [Test]
        public void ResolvesTypeOfAHeapObject()
        {
            CandidateObject candidate = _app.QueryInstances($"{ModuleFilter}!Shop::Customer").First();
            RemoteObject customer = _app.GetRemoteObject(candidate);
            Type remoteType = customer.GetRemoteType();

            Assert.That(remoteType, Is.Not.Null);
            Assert.That(remoteType.FullName, Does.EndWith("Shop::Customer"));
        }

        [Test]
        public void DiscoversExportedMethods()
        {
            CandidateObject candidate = _app.QueryInstances($"{ModuleFilter}!Shop::Customer").First();
            Type remoteType = _app.GetRemoteObject(candidate).GetRemoteType();
            List<string> methodNames = remoteType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Select(m => m.Name).ToList();

            Assert.That(methodNames, Is.SupersetOf(new[] { "GetLoyaltyPoints", "AddLoyaltyPoints", "Describe", "Kind" }),
                "Methods found:\n" + string.Join("\n", methodNames));
        }

        [Test]
        public void InvokesNativeMethodOnEveryCustomer()
        {
            List<long> points = _app.QueryInstances($"{ModuleFilter}!Shop::Customer")
                .Select(c => _app.GetRemoteObject(c).Dynamify())
                .Select(d => Convert.ToInt64((object)d.GetLoyaltyPoints()))
                .OrderBy(p => p)
                .ToList();

            Assert.That(points, Is.EqualTo(new long[] { 0, 450, 1200 }));
        }

        private static string StripModule(string fullTypeName)
        {
            int bang = fullTypeName.IndexOf('!');
            return bang >= 0 ? fullTypeName[(bang + 1)..] : fullTypeName;
        }
    }
}
