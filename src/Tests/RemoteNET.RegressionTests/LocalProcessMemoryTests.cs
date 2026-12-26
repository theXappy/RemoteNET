using RemoteNET.Access;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace RemoteNET.RegressionTests
{
    /// <summary>Memory access from outside the target: nothing is injected into it.</summary>
    [TestFixture, Category("Regression"), Category("Msvc")]
    public class LocalProcessMemoryTests
    {
        [Test]
        public void ReservesWritesReadsAndFrees()
        {
            const int page = 4096;
            using TargetProcess target = TargetProcess.Launch("MsvcShop");
            using LocalProcessMemory memory = new LocalProcessMemory(target.Process.Id);

            ulong address = memory.Allocate(page);
            Assert.That(memory.Read(address, page), Has.All.EqualTo(0));

            byte[] written = Enumerable.Range(0, page).Select(i => (byte)(i % 251)).ToArray();
            memory.Write(address, written);
            Assert.That(memory.Read(address, page), Is.EqualTo(written));

            // Windows hands out addresses in steps of 64 KB, so nothing can follow this page
            byte[] buffer = new byte[2 * page];
            Assert.That(memory.Read(address + 100, buffer), Is.EqualTo(page - 100));
            Assert.That(buffer.Take(page - 100), Is.EqualTo(written.Skip(100)));
            Assert.That(() => memory.Read(address, 2 * page), Throws.InstanceOf<AccessViolationException>());
            Assert.That(() => memory.Write(address, buffer), Throws.InstanceOf<AccessViolationException>());

            memory.Free(address);
            Assert.That(() => memory.Read(address, 1), Throws.InstanceOf<AccessViolationException>());
            Assert.That(() => memory.Free(address), Throws.InstanceOf<Win32Exception>());
            Assert.That(target.Process.HasExited, Is.False);
        }
    }
}
