namespace Bengine.Models.Flows;

using Bengine.Enums;

/// <summary>
/// A value a step uses, taken from the request.
/// </summary>
public sealed record FlowValue
{
    /// <summary>Gets where the value comes from.</summary>
    public required FlowValueSource Source { get; init; }

    /// <summary>Gets the name of the route parameter, query parameter, or body field.</summary>
    public required string Name { get; init; }

    /// <summary>Creates a value taken from a route parameter.</summary>
    /// <param name="name">The parameter's name.</param>
    /// <returns>The value.</returns>
    public static FlowValue Route(string name) => new() { Source = FlowValueSource.Route, Name = name };

    /// <summary>Creates a value taken from a query parameter.</summary>
    /// <param name="name">The parameter's name.</param>
    /// <returns>The value.</returns>
    public static FlowValue Query(string name) => new() { Source = FlowValueSource.Query, Name = name };

    /// <summary>Creates a value taken from a field of the request body.</summary>
    /// <param name="name">The field's name.</param>
    /// <returns>The value.</returns>
    public static FlowValue Body(string name) => new() { Source = FlowValueSource.Body, Name = name };
}
