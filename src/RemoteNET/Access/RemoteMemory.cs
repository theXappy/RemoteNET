using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RemoteNET.Access
{
    /// <summary>
    /// Memory of a target, accessed from outside. A bad address is an error here, not a crash there.
    /// </summary>
    public sealed class RemoteMemory : IDisposable
    {
        private const uint VmOperation = 0x8, VmRead = 0x10, VmWrite = 0x20, QueryInformation = 0x400;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool ReadProcessMemory(IntPtr process, nuint address, byte* buffer, nuint size, out nuint read);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool WriteProcessMemory(IntPtr process, nuint address, byte* buffer, nuint size, out nuint written);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nuint VirtualAllocEx(IntPtr process, nuint address, nuint size, uint type, uint protection);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr process, nuint address, nuint size, uint type);

        private IntPtr _process;

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

        private readonly RemoteNET.Processes.RemoteMachine _machine;
        private readonly int _processId;

        /// <summary>Memory of a process on another computer</summary>
        internal RemoteMemory(RemoteNET.Processes.RemoteMachine machine, int processId) => (_machine, _processId) = (machine, processId);

        internal bool HasExited => !GetExitCodeProcess(_process, out uint code) || code != 259 /* STILL_ACTIVE */;

        public RemoteMemory(int processId)
        {
            _process = OpenProcess(VmOperation | VmRead | VmWrite | QueryInformation, false, processId);
            if (_process == IntPtr.Zero)
                throw new Win32Exception();
        }

        /// <summary>Reads as much as possible up to the first unreadable page</summary>
        /// <returns>Number of bytes read</returns>
        public unsafe int Read(ulong address, Span<byte> buffer)
        {
            if (_machine != null)
                return _machine.ReadMemory(_processId, address, buffer);
            const int page = 4096;
            fixed (byte* start = buffer)
            {
                if (ReadProcessMemory(_process, (nuint)address, start, (nuint)buffer.Length, out nuint read) && (int)read == buffer.Length)
                    return buffer.Length;
                // One bad page fails the whole request: go page by page
                int done = 0;
                while (done < buffer.Length)
                {
                    int size = Math.Min(buffer.Length - done, page - (int)((address + (ulong)done) % page));
                    if (!ReadProcessMemory(_process, (nuint)(address + (ulong)done), start + done, (nuint)size, out read) || (int)read != size)
                        break;
                    done += size;
                }
                return done;
            }
        }

        /// <exception cref="AccessViolationException">Not all of it can be read</exception>
        public byte[] Read(ulong address, int size)
        {
            byte[] result = new byte[size];
            if (Read(address, result.AsSpan()) != size)
                throw new AccessViolationException($"Can't read {size} bytes at 0x{address:X}");
            return result;
        }

        /// <exception cref="AccessViolationException">The memory can't be written</exception>
        public unsafe void Write(ulong address, ReadOnlySpan<byte> bytes)
        {
            if (_machine != null)
            {
                _machine.WriteMemory(_processId, address, bytes);
                return;
            }
            fixed (byte* start = bytes)
            {
                if (!WriteProcessMemory(_process, (nuint)address, start, (nuint)bytes.Length, out nuint written) || (int)written != bytes.Length)
                    throw new AccessViolationException($"Can't write {bytes.Length} bytes at 0x{address:X}");
            }
        }

        /// <summary>Reserves zeroed memory in the target. It stays until it is freed or the target ends</summary>
        public ulong Allocate(int size)
        {
            if (_machine != null)
                return _machine.Allocate(_processId, size);
            const uint commitAndReserve = 0x3000, readWrite = 4;
            nuint address = VirtualAllocEx(_process, 0, (nuint)size, commitAndReserve, readWrite);
            return address != 0 ? address : throw new Win32Exception();
        }

        /// <summary>Frees memory from <see cref="Allocate"/></summary>
        public void Free(ulong address)
        {
            if (_machine != null)
            {
                _machine.Free(_processId, address);
                return;
            }
            const uint release = 0x8000;
            if (!VirtualFreeEx(_process, (nuint)address, 0, release))
                throw new Win32Exception();
        }

        public void Dispose()
        {
            if (_process != IntPtr.Zero)
                CloseHandle(_process);
            _process = IntPtr.Zero;
        }
    }
}
