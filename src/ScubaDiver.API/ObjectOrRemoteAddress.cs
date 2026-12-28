using ScubaDiver.API.Utils;
using System;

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
        /// .NET targets: identifies the object even when the garbage collector moves it, so it doesn't have to be pinned.
        /// 0 when only the address is known
        /// </summary>
        public long Handle { get; set; }
        /// <summary>Whether the diver keeps the object alive for our session, until it's released</summary>
        public bool IsHeld { get; set; }
        /// <summary>Number of items, for arrays and collections</summary>
        public int? Count { get; set; }
        /// <summary>Native targets: the C++ type, when it says more than <see cref="Type"/> (like "int" for a raw register)</summary>
        public string NativeType { get; set; }
        /// <summary>Set when a long string was cut. Holds the full length</summary>
        public int? FullLength { get; set; }
        /// <summary>Why the value couldn't be read</summary>
        public string Error { get; set; }
        public bool IsNull => IsRemoteAddress && RemoteAddress == 0 && Handle == 0;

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