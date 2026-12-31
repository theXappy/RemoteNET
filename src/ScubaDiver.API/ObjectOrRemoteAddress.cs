using ScubaDiver.API.Utils;
using System;
using System.Runtime.Serialization;

namespace ScubaDiver.API
{
    /// <summary>
    /// Either an encoded object (for primitive types like int, string, primitibe arrays...) or info of a remote object
    /// </summary>
    public class ObjectOrRemoteAddress
    {
        /// <summary>
        /// Whether <see cref="RemoteAddress"/> or <see cref="EncodedObject"/> are set.
        /// </summary>
        public bool IsRemoteAddress { get; set; }
        public bool IsType { get; set; }
        public string Type { get; set; }
        public string Assembly { get; set; }
        public ulong RemoteAddress { get; set; }
        public string EncodedObject { get; set; }
        /// <summary>
        /// The diver pinned the object for us, so the address stays valid until we let it go: with <see cref="Unpin"/>, or
        /// when this instance is collected
        /// </summary>
        public bool IsPinned { get; set; }
        /// <summary>Number of items, for arrays and collections</summary>
        public int? Count { get; set; }
        /// <summary>Native targets: the C++ type, when it says more than <see cref="Type"/> (like "int" for a raw register)</summary>
        public string NativeType { get; set; }
        /// <summary>Set when a long string was cut. Holds the full length</summary>
        public int? FullLength { get; set; }
        /// <summary>Why the value couldn't be read</summary>
        public string Error { get; set; }
        public bool IsNull => IsRemoteAddress && RemoteAddress == 0;

        private PinnedObject _pin;

        [OnDeserialized]
        private void OnReceived(StreamingContext _)
        {
            if (IsPinned && DiverCommunicator.Receiver != null)
                _pin = new PinnedObject(DiverCommunicator.Receiver, RemoteAddress);
        }

        /// <summary>Lets the object go before this instance is collected. The address must not be used anymore</summary>
        public void Unpin() => _pin?.Unpin();


        public static ObjectOrRemoteAddress FromObj(object o) =>
            new() { EncodedObject = PrimitivesEncoder.Encode(o), Type = o.GetType().FullName };

        public static ObjectOrRemoteAddress FromToken(ulong addr, string type) =>
            new() { IsRemoteAddress = true, RemoteAddress = addr, Type = type };
        public static ObjectOrRemoteAddress Null =>
            new() { IsRemoteAddress = true, RemoteAddress = 0, Type = typeof(object).FullName };

        public static ObjectOrRemoteAddress FromType(Type type) =>
            new() { Type = type.FullName, Assembly = type.Assembly.GetName().Name, IsType = true };

        public static ObjectOrRemoteAddress FromType(string fullName, string assembly) =>
            new() { Type = fullName, Assembly = assembly, IsType = true };

        public override string ToString()
        {
            if (IsNull)
                return "[ObjectOrRemoteAddress] NULL";
            if (IsRemoteAddress)
                return $"[ObjectOrRemoteAddress] RemoteAddress: 0x{RemoteAddress:x16}, Type: {Type}";
            return $"[ObjectOrRemoteAddress] EncodedObject: {EncodedObject}, Type: {Type}";
        }
    }
}