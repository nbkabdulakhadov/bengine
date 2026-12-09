namespace Bengine.Enums;

/// <summary>
/// Where a value a flow uses comes from.
/// </summary>
public enum FlowValueSource
{
    /// <summary>A parameter of the route, such as <c>id</c> in <c>/users/{id}</c>.</summary>
    Route,

    /// <summary>A parameter of the query string, such as <c>email</c> in <c>?email=a@x.io</c>.</summary>
    Query,

    /// <summary>A field of the JSON request body.</summary>
    Body,
}
