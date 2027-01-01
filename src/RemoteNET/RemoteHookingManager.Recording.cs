using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RemoteNET.Common;
using ScubaDiver.API.Interactions;

namespace RemoteNET;

/// <summary>
/// Hooks that stay inside the target. Unlike <see cref="HookMethod(MethodBase, HarmonyPatchPosition, DynamifiedHookCallback, RemoteObject)"/>,
/// a call doesn't wait for us: calls are recorded and read later, and rules are decided on the spot.
/// </summary>
public partial class RemoteHookingManager
{
    /// <summary>Describes a method for <see cref="RecordCalls"/> and <see cref="AddRule"/></summary>
    public static ObserveTarget Describe(MethodBase method, RemoteObject instance = null) => new()
    {
        TypeFullName = method.DeclaringType.FullName,
        MethodName = method.Name,
        DecoratedName = (method as IRttiMethodBase)?.MangledName,
        ParametersTypeFullNames = ParameterTypeNames(method),
        Instance = instance?.ToOora()
    };

    /// <summary>Records calls of methods, for <see cref="ReadCalls"/></summary>
    /// <returns>A token or an error for each method, in the same order</returns>
    public IReadOnlyList<ObserveResult> RecordCalls(ObserveRequest request) => _app.Communicator.Request<ObserveResponse>("observe", request).Results;

    /// <summary>Takes the calls that were recorded since the last time</summary>
    /// <param name="tokens">From <see cref="RecordCalls"/></param>
    /// <param name="waitMs">How long to wait for the first one</param>
    /// <returns>Objects in the calls are pinned, like in <see cref="RemoteApp.ReadMembers(IEnumerable{RemoteObject}, IEnumerable{string}, bool)"/></returns>
    public PollCallsResponse ReadCalls(IEnumerable<int> tokens, int max = 1000, int waitMs = 0) =>
        _app.Communicator.Request<PollCallsResponse>("poll_calls", new PollCallsRequest { Tokens = tokens.ToList(), Max = max, WaitMs = waitMs });

    /// <summary>Skips a method or replaces its result, whenever the rule's conditions hold</summary>
    /// <returns>A token for <see cref="Remove"/></returns>
    public int AddRule(AddRuleRequest rule) => _app.Communicator.Request<ObserveResult>("add_rule", rule).Token;

    /// <summary>Stops recordings and rules. Calls that weren't read yet are lost</summary>
    public void Remove(params int[] tokens) => _app.Communicator.Request<object>("unhook", new TokensRequest { Tokens = tokens.ToList() });
}
