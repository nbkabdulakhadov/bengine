namespace Bengine.Flows;

using System.Text.RegularExpressions;

/// <summary>
/// Reads a flow's route: its literal segments and its <c>{name}</c> parameters.
/// A route starts with <c>/</c> and has no empty segments; a segment is either
/// literal (letters, digits, <c>-</c>, <c>_</c>, <c>.</c>, <c>~</c>) or a whole
/// parameter whose name is an identifier.
/// </summary>
public static partial class FlowRoute
{
    /// <summary>Gets the route's segments, without the leading <c>/</c>.</summary>
    /// <param name="route">The route.</param>
    /// <returns>The segments; none for <c>/</c>.</returns>
    public static IReadOnlyList<string> Segments(string route) =>
        route.Trim('/').Length == 0 ? [] : route.Trim('/').Split('/');

    /// <summary>Gets the names of the route's parameters, in order.</summary>
    /// <param name="route">The route.</param>
    /// <returns>The parameter names.</returns>
    public static IReadOnlyList<string> Parameters(string route) =>
        [.. Segments(route).Select(ParameterName).OfType<string>()];

    /// <summary>Gets the name of a parameter segment (<c>{id}</c> → <c>id</c>), or <c>null</c> for a literal one.</summary>
    /// <param name="segment">The segment.</param>
    /// <returns>The parameter name, or <c>null</c>.</returns>
    public static string? ParameterName(string segment) =>
        segment.Length > 2 && segment[0] == '{' && segment[^1] == '}' ? segment[1..^1] : null;

    /// <summary>Checks a route.</summary>
    /// <param name="route">The route.</param>
    /// <returns>Why the route is not valid, or <c>null</c> when it is.</returns>
    public static string? Problem(string route)
    {
        if (string.IsNullOrEmpty(route) || route[0] != '/')
        {
            return "a route starts with '/'";
        }

        if (route.Length > 1 && route.EndsWith('/'))
        {
            return "a route does not end with '/'";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in Segments(route))
        {
            if (ParameterName(segment) is { } name)
            {
                if (!Identifier().IsMatch(name))
                {
                    return $"the parameter '{name}' is not a name (letters, digits, '_')";
                }

                if (!seen.Add(name))
                {
                    return $"the parameter '{name}' appears twice";
                }
            }
            else if (!Literal().IsMatch(segment))
            {
                return segment.Length == 0
                    ? "a route has no empty segments ('//')"
                    : $"the segment '{segment}' may only hold letters, digits, '-', '_', '.', '~', or be a whole {{parameter}}";
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the route's shape, in which every parameter is <c>{}</c>, so two routes
    /// that differ only in their parameters' names compare equal.
    /// </summary>
    /// <param name="route">The route.</param>
    /// <returns>The shape, in lower case.</returns>
    public static string Shape(string route) =>
        "/" + string.Join('/', Segments(route).Select(s => ParameterName(s) is null ? s.ToLowerInvariant() : "{}"));

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    [GeneratedRegex("^[A-Za-z0-9._~-]+$")]
    private static partial Regex Literal();
}
