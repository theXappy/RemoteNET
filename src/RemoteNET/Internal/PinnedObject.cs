using System;
using System.Threading;
using ScubaDiver.API;

namespace RemoteNET.Internal
{
    /// <summary>A pin that the diver made for us. It's taken back once, by <see cref="Unpin"/> or when this is collected</summary>
    internal sealed class PinnedObject
    {
        private readonly DiverCommunicator _communicator;
        private readonly ulong _address;
        private int _isUnpinned;

        public PinnedObject(DiverCommunicator communicator, ulong address)
        {
            _communicator = communicator;
            _address = address;
        }

        public void Unpin()
        {
            if (Interlocked.Exchange(ref _isUnpinned, 1) == 0)
                _communicator.UnpinLater(_address);
            GC.SuppressFinalize(this);
        }

        ~PinnedObject() => Unpin();
    }
}
