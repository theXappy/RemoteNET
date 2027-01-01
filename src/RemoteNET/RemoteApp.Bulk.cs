using System;
using System.Collections.Generic;
using System.Linq;
using RemoteNET.Internal.Reflection.DotNet;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Object;

namespace RemoteNET;

/// <summary>Work on many objects per request, so big lists stay fast</summary>
public abstract partial class RemoteApp
{
    /// <summary>
    /// Finds objects and gets them, all in one request. They stay pinned in the target as long as we use them.
    /// </summary>
    /// <param name="typeFullNameFilter">Full type name. '*' matches any text</param>
    /// <param name="total">How many there are, also beyond <paramref name="limit"/></param>
    /// <param name="includeDerived">.NET targets: also objects of types that inherit from a matching one</param>
    public IReadOnlyList<RemoteObject> GetRemoteObjects(string typeFullNameFilter, out int total, int limit = 1000, bool includeDerived = false)
    {
        int count = 0;
        IReadOnlyList<RemoteObject> objects = GetRemoteObjects(() =>
        {
            FindObjectsResponse found = Communicator.Request<FindObjectsResponse>("find_objects", new FindObjectsRequest
            {
                TypeFilter = typeFullNameFilter,
                Limit = limit,
                IncludeDerived = includeDerived
            });
            count = found.Total;
            return found.Items;
        });
        total = count;
        return objects;
    }

    protected virtual IReadOnlyList<RemoteObject> GetRemoteObjects(Func<List<ObjectOrRemoteAddress>> find) => find().Select(GetRemoteObject).ToList();

    /// <inheritdoc cref="GetRemoteObjects(string, out int, int, bool)"/>
    public IReadOnlyList<RemoteObject> GetRemoteObjects(string typeFullNameFilter, int limit = 1000, bool includeDerived = false) =>
        GetRemoteObjects(typeFullNameFilter, out _, limit, includeDerived);

    public int CountInstances(string typeFullNameFilter)
    {
        GetRemoteObjects(typeFullNameFilter, out int total, limit: 0);
        return total;
    }

    /// <summary>Reads members of many objects at once (.NET targets)</summary>
    /// <param name="members">Names, or paths like "Customer.Name". Null reads every field</param>
    /// <param name="runGetters">Property getters are code in the target, so they only run when this is set</param>
    /// <returns>
    /// One result per object, in the same order. Objects in them stay pinned until you make a <see cref="RemoteObject"/>
    /// of them, with <see cref="GetRemoteObject(ObjectOrRemoteAddress)"/>, and it's collected
    /// </returns>
    public IReadOnlyList<ObjectMembers> ReadMembers(IEnumerable<RemoteObject> objects, IEnumerable<string> members = null, bool runGetters = false)
    {
        List<RemoteObject> targets = objects.ToList();
        IReadOnlyList<ObjectMembers> results = ReadMembers(targets.Select(o => o.ToOora()), members, runGetters);
        GC.KeepAlive(targets);
        return results;
    }

    public ObjectMembers ReadStaticMembers(string typeFullName, string assembly = null, IEnumerable<string> members = null, bool runGetters = false) =>
        ReadMembers(new[] { ObjectOrRemoteAddress.FromType(typeFullName, assembly) }, members, runGetters)[0];

    private IReadOnlyList<ObjectMembers> ReadMembers(IEnumerable<ObjectOrRemoteAddress> targets, IEnumerable<string> members, bool runGetters) =>
        Communicator.Request<ReadMembersResponse>("read_members", new ReadMembersRequest
        {
            Targets = targets.ToList(),
            Members = members?.ToList(),
            RunGetters = runGetters
        }).Results;

    /// <summary>Reads a part of an array or collection (.NET targets)</summary>
    /// <returns>Objects in it are pinned, like in <see cref="ReadMembers(IEnumerable{RemoteObject}, IEnumerable{string}, bool)"/></returns>
    public ReadItemsResponse ReadItems(RemoteObject collection, int offset = 0, int count = 100)
    {
        ReadItemsResponse response = Communicator.Request<ReadItemsResponse>("read_items", new ReadItemsRequest { Target = collection.ToOora(), Offset = offset, Count = count });
        GC.KeepAlive(collection);
        return response;
    }

    /// <summary>Sets a field or property. The value is converted to its type (.NET targets)</summary>
    public void SetMember(RemoteObject target, string member, object value)
    {
        SetMember(target.ToOora(), member, value);
        GC.KeepAlive(target);
    }

    public void SetStaticMember(string typeFullName, string assembly, string member, object value) =>
        SetMember(ObjectOrRemoteAddress.FromType(typeFullName, assembly), member, value);

    private void SetMember(ObjectOrRemoteAddress target, string member, object value)
    {
        Communicator.Request<InvocationResults>("set_field", new FieldSetRequest { Target = target, FieldName = member, Value = ToOora(value) });
        GC.KeepAlive(value);
    }

    /// <summary>
    /// Calls a method by its name, without getting its type first. The target chooses the overload and converts the
    /// arguments to what it takes.
    /// </summary>
    /// <param name="method">Its name. On native targets, a mangled name also works</param>
    /// <param name="parameterTypes">Full names, to choose between overloads (.NET targets)</param>
    /// <param name="onUiThread">Run on the UI thread of the target (WPF and WinForms)</param>
    /// <returns>An object in it is pinned, like in <see cref="ReadMembers(IEnumerable{RemoteObject}, IEnumerable{string}, bool)"/></returns>
    public InvocationResults Invoke(RemoteObject target, string method, IEnumerable<object> args = null, IEnumerable<string> parameterTypes = null, bool onUiThread = false)
    {
        InvocationResults results = Invoke(target.ToOora(), method, args, parameterTypes, onUiThread);
        GC.KeepAlive(target);
        return results;
    }

    /// <param name="method">".ctor" creates an object</param>
    /// <inheritdoc cref="Invoke(RemoteObject, string, IEnumerable{object}, IEnumerable{string}, bool)"/>
    public InvocationResults InvokeStatic(string typeFullName, string assembly, string method, IEnumerable<object> args = null, IEnumerable<string> parameterTypes = null, bool onUiThread = false) =>
        Invoke(ObjectOrRemoteAddress.FromType(typeFullName, assembly), method, args, parameterTypes, onUiThread);

    private InvocationResults Invoke(ObjectOrRemoteAddress target, string method, IEnumerable<object> args, IEnumerable<string> parameterTypes, bool onUiThread)
    {
        List<object> values = args?.ToList() ?? new List<object>();
        InvocationResults results = Communicator.Request<InvocationResults>("invoke", new InvocationRequest
        {
            Target = target,
            MethodName = method,
            Parameters = values.Select(ToOora).ToList(),
            ParameterTypes = parameterTypes?.ToList(),
            OnUiThread = onUiThread
        });
        GC.KeepAlive(values);
        return results;
    }

    private static ObjectOrRemoteAddress ToOora(object value) =>
        value as ObjectOrRemoteAddress ?? ManagedRemoteFunctionsInvokeHelper.CreateRemoteParameter(value);
}
