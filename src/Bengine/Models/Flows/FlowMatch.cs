namespace Bengine.Models.Flows;

/// <summary>
/// One condition of the rows a step works on: the column equals the value.
/// </summary>
public sealed record FlowMatch
{
    /// <summary>Gets the column's name.</summary>
    public required string Column { get; init; }

    /// <summary>Gets the value the column must equal.</summary>
    public required FlowValue Value { get; init; }
}
