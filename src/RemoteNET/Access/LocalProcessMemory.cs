using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RemoteNET.Access
{
    /// <summary>Memory of another process on this computer</summary>
    public sealed class LocalProcessMemory : IProcessMemory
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

        [DllImport("kernel32.dll")]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

        private IntPtr _process;

        internal bool HasExited => !GetExitCodeProcess(_process, out uint code) || code != 259 /* STILL_ACTIVE */;

        public LocalProcessMemory(int processId)
        {
            _process = OpenProcess(VmOperation | VmRead | VmWrite | QueryInformation, false, processId);
            if (_process == IntPtr.Zero)
                throw new Win32Exception();
        }

        public unsafe int Read(ulong address, Span<byte> buffer)
        {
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

        public unsafe void Write(ulong address, ReadOnlySpan<byte> bytes)
        {
            fixed (byte* start = bytes)
            {
                if (!WriteProcessMemory(_process, (nuint)address, start, (nuint)bytes.Length, out nuint written) || (int)written != bytes.Length)
                    throw new AccessViolationException($"Can't write {bytes.Length} bytes at 0x{address:X}");
            }
        }

        public ulong Allocate(int size)
        {
            const uint commitAndReserve = 0x3000, readWrite = 4;
            nuint address = VirtualAllocEx(_process, 0, (nuint)size, commitAndReserve, readWrite);
            return address != 0 ? address : throw new Win32Exception();
        }

        public void Free(ulong address)
        {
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
