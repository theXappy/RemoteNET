using ScubaDiver.API.Exceptions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RemoteNET.Access;

namespace RemoteNET.RegressionTests
{
    /// <summary>
    /// The offensive GC: native objects handed out by RemoteNET are pinned, and a pinned object must survive its
    /// owner deleting it. Uses its own MsvcShop process, because the test deletes objects and MsvcShopTests relies on
    /// exact instance counts.
    /// </summary>
    [TestFixture, Category("Regression"), Category("Msvc")]
    public class MsvcPinningTests
    {
        private const string TargetName = "MsvcShop";
        private const string ModuleFilter = "MsvcShop*";

        private TargetProcess _target = null!;
        private UnmanagedRemoteApp _app = null!;

        [OneTimeSetUp]
        public void LaunchAndInject()
        {
            _target = TargetProcess.Launch(TargetName);
            try
            {
                // No setup step for pinning: the offensive GC is on from the moment the diver starts.
                _app = (UnmanagedRemoteApp)Connector.Connect(_target.Process, RuntimeType.Unmanaged);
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

        [Test]
        public void PinnedObjectSurvivesItsOwnerDeletingIt()
        {
            // "OBJ Shop::Customer 0x..." lines are the target's ground truth.
            ulong address = _target.StdoutLines
                .Select(l => l.Trim().Split(' '))
                .Where(p => p.Length == 3 && p[0] == "OBJ" && p[1] == "Shop::Customer")
                .Select(p => Convert.ToUInt64(p[2], 16))
                .First();
            CandidateObject candidate = _app.QueryInstances($"{ModuleFilter}!Shop::Customer").First(c => c.Address == address);

            dynamic customer = _app.GetRemoteObject(candidate).Dynamify();
            long pointsBefore = ReturnedInt32((object)customer.GetLoyaltyPoints());
            ulong vftableBefore = ReadPointer(address);

            _target.SendLine($"DELETE 0x{address:X}");
            Assert.That(_target.WaitForLine($"DELETED 0x{address:X}", TimeSpan.FromSeconds(10)), Is.True,
                "Target did not confirm the delete.\n" + _target.OutputSoFar);

            // The destructor was skipped and the memory was not freed: the object is untouched and still usable.
            Assert.That(ReadPointer(address), Is.EqualTo(vftableBefore),
                "The pinned object's vftable changed after delete (its destructor ran).\n" + _target.OutputSoFar);
            Assert.That(ReturnedInt32((object)customer.GetLoyaltyPoints()), Is.EqualTo(pointsBefore));
        }

        /// <summary>Its wrappers can be collected once this returns</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Use(Func<object> getWrapper) => getWrapper();

        private static void CollectWrappers()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        [Test]
        public void CollectedWrappersUnpinTheirObjects()
        {
            CandidateObject candidate = _app.QueryInstances($"{ModuleFilter}!Shop::Product").First();
            void AssertPins(int count)
            {
                for (int i = 0; i < count; i++)
                    Assert.That(_app.Communicator.UnpinObject(candidate.Address), Is.True);
                Assert.That(() => _app.Communicator.UnpinObject(candidate.Address), Throws.TypeOf<RemoteException>());
            }

            Use(() => _app.GetRemoteObject(candidate));
            CollectWrappers();
            AssertPins(0);

            // A cast has a pin of its own, so either wrapper can be collected first
            RemoteObject product = _app.GetRemoteObject(candidate);
            Use(() => product.Cast(_app.GetRemoteType("Shop::Entity", "MsvcShop.exe")));
            CollectWrappers();
            AssertPins(1);

            RemoteObject cast = CastAndForget();
            CollectWrappers();
            AssertPins(1);
            GC.KeepAlive((product, cast));

            [MethodImpl(MethodImplOptions.NoInlining)]
            RemoteObject CastAndForget() => _app.GetRemoteObject(candidate).Cast(_app.GetRemoteType("Shop::Entity", "MsvcShop.exe"));
        }

        [Test]
        public void FoundObjectsStayPinnedWhileTheyAreUsed()
        {
            RemoteObject found = _app.GetRemoteObjects($"{ModuleFilter}!Shop::Billing::Invoice").First();
            found.GetRemoteType();
            CollectWrappers();
            Assert.That(_app.Communicator.UnpinObject(found.RemoteToken), Is.True, "Pinned when it was found");
            Assert.That(_app.Communicator.UnpinObject(found.RemoteToken), Is.True, "Pinned when its type was needed");
            GC.KeepAlive(found);
        }

        private static long ReturnedInt32(object value) => value switch
        {
            nuint raw => unchecked((int)(uint)(ulong)raw),
            nint raw => unchecked((int)(long)raw),
            _ => Convert.ToInt64(value),
        };

        private ulong ReadPointer(ulong address)
        {
            byte[] buffer = new byte[8];
            Assert.That(ReadProcessMemory(_target.Process.Handle, (IntPtr)(long)address, buffer, (IntPtr)8, out _), Is.True,
                $"Can't read 0x{address:X}");
            return BitConverter.ToUInt64(buffer, 0);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);
    }
}
