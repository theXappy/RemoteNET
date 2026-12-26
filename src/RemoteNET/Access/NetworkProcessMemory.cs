using System;
using System.Collections.Generic;
using System.Globalization;
using RemoteNET.Processes;

namespace RemoteNET.Access
{
    /// <summary>Memory of a process on another computer, accessed through the server that runs there</summary>
    internal sealed class NetworkProcessMemory : IProcessMemory
    {
        private const int LargestRead = 16 << 20;

        private readonly RemoteMachine _machine;
        private readonly int _processId;

        public NetworkProcessMemory(RemoteMachine machine, int processId) => (_machine, _processId) = (machine, processId);

        public int Read(ulong address, Span<byte> buffer)
        {
            int done = 0;
            while (done < buffer.Length)
            {
                int size = Math.Min(buffer.Length - done, LargestRead);
                byte[] part = Convert.FromBase64String(_machine.Ask<string>("/memory/read", At(address + (ulong)done, size)));
                part.CopyTo(buffer.Slice(done));
                done += part.Length;
                if (part.Length < size)
                    break;
            }
            return done;
        }

        public void Write(ulong address, ReadOnlySpan<byte> bytes) =>
            _machine.Ask<bool>("/memory/write", At(address), Convert.ToBase64String(bytes));

        public ulong Allocate(int size) => _machine.Ask<ulong>("/memory/allocate", At(0, size));

        public void Free(ulong address) => _machine.Ask<bool>("/memory/free", At(address));

        private Dictionary<string, string> At(ulong address, int size = 0) => new()
        {
            ["pid"] = _processId.ToString(CultureInfo.InvariantCulture),
            ["address"] = address.ToString(CultureInfo.InvariantCulture),
            ["size"] = size.ToString(CultureInfo.InvariantCulture),
        };

        /// <summary>The machine belongs to whoever opened it</summary>
        public void Dispose()
        {
        }
    }
}
