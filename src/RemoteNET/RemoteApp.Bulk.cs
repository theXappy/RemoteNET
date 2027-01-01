using System;
using System.Collections.Generic;
using System.Linq;
using ScubaDiver.API;
using ScubaDiver.API.Interactions;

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
}
