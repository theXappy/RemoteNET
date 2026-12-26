using System.Reflection;
using RemoteNET.Access;
using RemoteNET.Common;
using ScubaDiver.API.Hooking;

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

        // Ground truth printed by the target: type name -> addresses of the objects it created.
        private Dictionary<string, HashSet<ulong>> _realObjects = new();

        [OneTimeSetUp]
        public void LaunchAndInject()
        {
            _target = TargetProcess.Launch(TargetName);
            try
            {
                RemoteApp app = Connector.Connect(_target.Process, RuntimeType.Unmanaged);
                Assert.That(app, Is.InstanceOf<UnmanagedRemoteApp>(), "Connect should return an unmanaged remote app");
                _app = (UnmanagedRemoteApp)app;

                _realObjects = ParseRealObjects(_target.StdoutLines);
                Assert.That(_realObjects, Is.Not.Empty, "Target did not report its object addresses");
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
        public void FindsEveryRealInstance(string typeName, int expectedCount)
        {
            // Sanity: the target itself created what we think it did.
            Assert.That(RealAddresses(typeName), Has.Count.EqualTo(expectedCount), "Target's own report");

            List<CandidateObject> candidates = _app.QueryInstances($"{ModuleFilter}!{typeName}").ToList();
            HashSet<ulong> found = candidates.Select(c => c.Address).ToHashSet();

            Assert.That(found, Is.SupersetOf(RealAddresses(typeName)),
                $"Every {typeName} the target created must be found.\n" + Describe(typeName, candidates));
            Assert.That(candidates.Select(c => StripModule(c.TypeFullName)), Has.All.EqualTo(typeName));
        }

        [TestCase("Shop::Customer")]
        [TestCase("Shop::Product")]
        [TestCase("Shop::DigitalProduct")]
        [TestCase("Shop::Billing::Invoice")]
        [TestCase("Shop::Inventory")]
        public void ReportsNoPhantomInstances(string typeName)
        {
            List<CandidateObject> candidates = _app.QueryInstances($"{ModuleFilter}!{typeName}").ToList();
            List<ulong> phantoms = candidates.Select(c => c.Address).Distinct().Except(RealAddresses(typeName)).ToList();

            Assert.That(phantoms, Is.Empty, Describe(typeName, candidates));
        }

        [Test]
        public void ResolvesTypeOfAHeapObject()
        {
            RemoteObject customer = _app.GetRemoteObject(RealCandidates("Shop::Customer").First());
            Type remoteType = customer.GetRemoteType();

            Assert.That(remoteType, Is.Not.Null);
            Assert.That(remoteType.FullName, Does.EndWith("Shop::Customer"));
        }

        [Test]
        public void DiscoversExportedMethods()
        {
            Type remoteType = _app.GetRemoteObject(RealCandidates("Shop::Customer").First()).GetRemoteType();
            List<string> methodNames = remoteType
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Select(m => m.Name).ToList();

            Assert.That(methodNames, Is.SupersetOf(new[] { "GetLoyaltyPoints", "AddLoyaltyPoints", "Describe", "Kind" }),
                "Methods found:\n" + string.Join("\n", methodNames));
        }

        [Test]
        public void InvokesNativeMethodOnEveryCustomer()
        {
            List<long> points = RealCandidates("Shop::Customer")
                .Select(c => _app.GetRemoteObject(c).Dynamify())
                .Select(d => ReturnedInt32((object)d.GetLoyaltyPoints()))
                .OrderBy(p => p)
                .ToList();

            Assert.That(points, Is.EqualTo(new long[] { 0, 450, 1200 }));
        }

        [Test]
        public void HooksGetCharPointersAsAddresses()
        {
            RemoteObject customer = _app.GetRemoteObject(RealCandidates("Shop::Customer").First());
            MethodInfo isNamed = customer.GetRemoteType().GetMethods((BindingFlags)0xffff).Single(m => m.Name == "IsNamed");
            ulong name = _app.Marshal.CreateRemoteString("Alice Cohen");

            object? hookedArg = null;
            DynamifiedHookCallback hook = (HookContext context, dynamic instance, dynamic[] args, ref dynamic retValue) => hookedArg = args[0];
            _app.HookingManager.HookMethod(isNamed, HarmonyPatchPosition.Prefix, hook);
            try
            {
                customer.Dynamify().IsNamed(name);
            }
            finally
            {
                _app.HookingManager.UnhookMethod(isNamed, hook);
            }

            Assert.That(hookedArg, Is.EqualTo(name).And.TypeOf<ulong>());
            Assert.That(_app.Marshal.PtrToStringAnsi(name), Is.EqualTo("Alice Cohen"));
        }

        //
        // Helpers
        //

        /// <summary>
        /// Native calls return the raw RAX/EAX value (as nuint). For a C++ <c>int</c> return only the low
        /// 32 bits are defined, so that's all we look at.
        /// </summary>
        private static long ReturnedInt32(object value) => value switch
        {
            nuint raw => unchecked((int)(uint)(ulong)raw),
            nint raw => unchecked((int)(long)raw),
            _ => Convert.ToInt64(value),
        };

        private IReadOnlyCollection<ulong> RealAddresses(string typeName) =>
            _realObjects.TryGetValue(typeName, out var set) ? set : new HashSet<ulong>();

        /// <summary>Candidates RemoteNET returned that are objects the target really created.</summary>
        private List<CandidateObject> RealCandidates(string typeName)
        {
            List<CandidateObject> candidates = _app.QueryInstances($"{ModuleFilter}!{typeName}")
                .Where(c => RealAddresses(typeName).Contains(c.Address))
                .ToList();
            Assert.That(candidates, Is.Not.Empty, $"No real {typeName} found by the heap scan");
            return candidates;
        }

        private string Describe(string typeName, IEnumerable<CandidateObject> candidates) =>
            "Real (from target):\n" + string.Join("\n", RealAddresses(typeName).Select(a => $"  0x{a:X16}")) +
            "\nFound by RemoteNET:\n" + string.Join("\n", candidates.Select(c =>
                $"  0x{c.Address:X16} {c.TypeFullName}{(RealAddresses(typeName).Contains(c.Address) ? "" : "   <-- not a real object")}"));

        private static Dictionary<string, HashSet<ulong>> ParseRealObjects(IEnumerable<string> stdoutLines)
        {
            // Lines look like: OBJ Shop::Billing::Invoice 0x1B9ADED1DF0
            var result = new Dictionary<string, HashSet<ulong>>();
            foreach (string line in stdoutLines)
            {
                string[] parts = line.Trim().Split(' ');
                if (parts.Length != 3 || parts[0] != "OBJ")
                    continue;
                ulong address = Convert.ToUInt64(parts[2], 16);
                if (!result.TryGetValue(parts[1], out var set))
                    result[parts[1]] = set = new HashSet<ulong>();
                set.Add(address);
            }
            return result;
        }

        private static string StripModule(string fullTypeName)
        {
            int bang = fullTypeName.IndexOf('!');
            return bang >= 0 ? fullTypeName[(bang + 1)..] : fullTypeName;
        }
    }
}
