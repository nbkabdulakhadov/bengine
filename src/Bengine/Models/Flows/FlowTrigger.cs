namespace Bengine.Models.Flows;

using Bengine.Enums;

/// <summary>
/// The HTTP request that starts a flow.
/// </summary>
public sealed record FlowTrigger
{
    /// <summary>Gets the HTTP method.</summary>
    public required HttpVerb Method { get; init; }

    /// <summary>Gets the route, starting with <c>/</c>; <c>{name}</c> segments are route parameters (<c>/users/{id}</c>).</summary>
    public required string Route { get; init; }
}
