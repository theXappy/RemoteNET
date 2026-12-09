using RemoteNET.Internal;
using System;
using System.Diagnostics;
using System.Dynamic;
using System.Linq;
using System.Reflection;

namespace RemoteNET;

[DebuggerDisplay("Dynamic Proxy of char* at {Address}")]
public class DynamicRemoteCharStar : DynamicObject
{
    private readonly ManagedRemoteApp _app;
    public ulong Address { get; set; }
    private string _cachedString;

    /// <summary>
    /// A `char*` from the target. It's often a binary buffer rather than a string, so nothing is read until asked:
    /// <see cref="ReadBytes"/> for raw bytes, <see cref="ReadString"/> (or converting to `string`, or a string member
    /// like `.Length`) to read it as a NUL-terminated string.
    /// </summary>
    public DynamicRemoteCharStar(ManagedRemoteApp app, ulong address, string initialValue)
    {
        _app = app;
        Address = address;
        _cachedString = initialValue;
    }

    private string _innerString => _cachedString ??= ReadString();

    /// <summary>
    /// Reads the target memory as a NUL-terminated ANSI string, at most <paramref name="maxBytes"/> bytes.
    /// Reads one memory page at a time and stops at the first NUL, so it never reads past the page holding the NUL.
    /// The address must point at readable memory: reading a bad address kills the target.
    /// </summary>
    public string ReadString(int maxBytes = 4096)
    {
        const int PageSize = 0x1000;
        var bytes = new System.Collections.Generic.List<byte>();
        ulong current = Address;
        while (bytes.Count < maxBytes)
        {
            int chunk = (int)Math.Min(PageSize - (current % PageSize), (ulong)(maxBytes - bytes.Count));
            byte[] buffer = _app.Marshal.Read(new IntPtr((long)current), chunk);
            int nul = Array.IndexOf(buffer, (byte)0);
            if (nul >= 0)
            {
                bytes.AddRange(buffer.Take(nul));
                break;
            }
            bytes.AddRange(buffer);
            current += (ulong)chunk;
        }
        return System.Text.Encoding.Default.GetString(bytes.ToArray());
    }

    public byte[] ReadBytes(int num)
    {
        byte[] output = new byte[num];
        _app.Marshal.Read(new IntPtr((long)Address), output, 0, num);
        return output;
    }

    public override bool TryGetMember(GetMemberBinder binder, out object result)
    {
        result = _innerString.GetType().GetProperty(binder.Name)?.GetValue(_innerString);
        if (result == null)
        {
            result = _innerString.GetType().GetField(binder.Name)?.GetValue(_innerString);
        }

        return result != null;
    }

    public override bool TrySetMember(SetMemberBinder binder, object value)
    {
        var propertyInfo = _innerString.GetType().GetProperty(binder.Name);
        if (propertyInfo != null)
        {
            propertyInfo.SetValue(_innerString, value);
            return true;
        }

        var fieldInfo = _innerString.GetType().GetField(binder.Name);
        if (fieldInfo != null)
        {
            fieldInfo.SetValue(_innerString, value);
            return true;
        }

        return false;
    }

    public override bool TryInvokeMember(InvokeMemberBinder binder, object[] args, out object result)
    {
        var methodName = binder.Name;
        var methodInfos = _innerString.GetType().GetMethods().Where(method => method.Name == methodName).ToList();

        if (methodInfos.Count == 0)
        {
            result = null;
            return false;
        }

        // Find the method with matching parameter types or compatible parameter types
        var argumentTypes = args.Select(arg => arg.GetType()).ToArray();
        var methodInfo = methodInfos.FirstOrDefault(m => ParametersMatch(m.GetParameters(), argumentTypes));

        if (methodInfo == null)
        {
            result = null;
            return false;
        }

        result = methodInfo.Invoke(_innerString, args);
        return true;
    }

    private static bool ParametersMatch(ParameterInfo[] parameters, Type[] argumentTypes)
    {
        if (parameters.Length != argumentTypes.Length)
        {
            return false;
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            if (!parameters[i].ParameterType.IsAssignableFrom(argumentTypes[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static implicit operator string(DynamicRemoteCharStar obj) => obj._innerString;


    #region ToString / GetHashCode / Equals

    public override string ToString()
    {
        // Doesn't read the memory: tools print every argument, and a `char*` is often a binary buffer.
        return $"char* 0x{Address:X16}";
    }

    public override int GetHashCode()
    {
        // No "GetHashCode" method, target is not a .NET object
        // TODO: Return token?
        throw new NotImplementedException("Hashcode not implemented for non-managed objects");
    }
    public override bool Equals(object obj)
    {
        if (obj is DynamicRemoteCharStar drcs)
            return drcs.Address == Address;
        return _innerString.Equals(obj);
    }
    #endregion
}