using System;
using System.Threading;

namespace ScubaDiver.API
{
    /// <summary>One pin that the diver made for us. It's taken back when nobody uses this instance anymore</summary>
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
