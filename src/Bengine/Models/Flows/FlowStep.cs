namespace Bengine.Models.Flows;

using Bengine.Enums;

/// <summary>
/// One step of a flow. Which members apply depends on <see cref="Kind"/>.
/// </summary>
public sealed class FlowStep
{
    /// <summary>Gets what the step does.</summary>
    public required FlowStepKind Kind { get; init; }

    /// <summary>
    /// Gets the columns the step takes from the request body, each from the body
    /// field of the same name: the ones checked (<see cref="FlowStepKind.Validate"/>)
    /// or written (<see cref="FlowStepKind.Insert"/>, <see cref="FlowStepKind.Update"/>).
    /// </summary>
    public IReadOnlyList<string> Fields { get; init; } = [];

    /// <summary>
    /// Gets the conditions the row must meet, all of them
    /// (<see cref="FlowStepKind.Find"/>, <see cref="FlowStepKind.Update"/>, <see cref="FlowStepKind.Delete"/>).
    /// </summary>
    public IReadOnlyList<FlowMatch> Match { get; init; } = [];

    /// <summary>Gets the columns a <see cref="FlowStepKind.List"/> can be filtered on, by equality, through the query string.</summary>
    public IReadOnlyList<string> Filters { get; init; } = [];

    /// <summary>Gets the columns a <see cref="FlowStepKind.List"/> can be sorted on (<c>?sort=name</c>, <c>?sort=-name</c>).</summary>
    public IReadOnlyList<string> Sorts { get; init; } = [];

    /// <summary>Gets the rows a <see cref="FlowStepKind.List"/> page holds when the request does not say (at most 1000).</summary>
    public int? PageSize { get; init; }

    /// <summary>Gets the HTTP status a <see cref="FlowStepKind.Return"/> answers with.</summary>
    public int? Status { get; init; }
}
