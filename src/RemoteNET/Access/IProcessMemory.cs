using System;

namespace RemoteNET.Access
{
    /// <summary>
    /// Memory of one process, accessed from outside. A bad address is an error here, not a crash there.
    /// </summary>
    public interface IProcessMemory : IDisposable
    {
        /// <summary>Reads as much as possible up to the first unreadable page</summary>
        /// <returns>Number of bytes read</returns>
        int Read(ulong address, Span<byte> buffer);

        /// <exception cref="AccessViolationException">The memory can't be written</exception>
        void Write(ulong address, ReadOnlySpan<byte> bytes);

        /// <summary>Reserves zeroed memory in the process. It stays until it is freed or the process ends</summary>
        ulong Allocate(int size);

        /// <summary>Frees memory from <see cref="Allocate"/></summary>
        void Free(ulong address);
    }

    public static class ProcessMemoryExtensions
    {
        /// <exception cref="AccessViolationException">Not all of it can be read</exception>
        public static byte[] Read(this IProcessMemory memory, ulong address, int size)
        {
            byte[] result = new byte[size];
            if (memory.Read(address, result.AsSpan()) != size)
                throw new AccessViolationException($"Can't read {size} bytes at 0x{address:X}");
            return result;
        }
    }
}
