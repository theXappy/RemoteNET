using RemoteNET.Common;
using ScubaDiver.API;
using ScubaDiver.API.Hooking;
using System;
using System.Reflection;

namespace RemoteNET;

public abstract class RemoteObject
{
    /// <summary>The address. Reading it pins the object, if it isn't yet</summary>
    public abstract ulong RemoteToken { get; }
    /// <summary>Known without asking the target, unlike <see cref="GetRemoteType"/></summary>
    public abstract string TypeFullName { get; }
    /// <summary>How the target recognizes this object, with what is known about it so far</summary>
    public abstract ObjectOrRemoteAddress ToOora();

    /// <summary>
    /// Stops keeping an object from a request about many alive, without waiting for this proxy to be collected.
    /// Pinned objects stay as they are
    /// </summary>
    public abstract void Release();

    public abstract dynamic Dynamify();

    public abstract ObjectOrRemoteAddress GetItem(ObjectOrRemoteAddress key);
    public abstract RemoteObject Cast(Type t);
    public abstract bool Hook(MethodBase methodToHook, HarmonyPatchPosition pos, DynamifiedHookCallback hookAction);

    public abstract Type GetRemoteType();
    public new Type GetType() => GetRemoteType();
}