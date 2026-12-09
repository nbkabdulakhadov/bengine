namespace Bengine.Models.Flows;

using Bengine.Abstractions;

/// <summary>
/// A unit of business logic: a trigger and the steps that run when it fires.
/// Flows are part of the schema, so one flow becomes the same API in every
/// language the schema is generated to.
/// </summary>
public sealed class Flow : INamed
{
    /// <summary>Gets the flow's name, unique in the schema (for example <c>users.create</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Gets the name of the table the flow works on.</summary>
    public required string Table { get; init; }

    /// <summary>Gets the schema of the table, or <c>null</c> for the default one.</summary>
    public string? TableSchema { get; init; }

    /// <summary>Gets what starts the flow.</summary>
    public required FlowTrigger Trigger { get; init; }

    /// <summary>Gets the steps, in the order they run.</summary>
    public required IReadOnlyList<FlowStep> Steps { get; init; }

    /// <summary>Gets an optional description.</summary>
    public string? Comment { get; init; }
}
