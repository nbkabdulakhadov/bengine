namespace Bengine.Enums;

/// <summary>
/// The HTTP method that triggers a flow.
/// </summary>
public enum HttpVerb
{
    /// <summary>Reads without changing anything (<c>GET</c>).</summary>
    Get,

    /// <summary>Creates something (<c>POST</c>).</summary>
    Post,

    /// <summary>Replaces something (<c>PUT</c>).</summary>
    Put,

    /// <summary>Changes part of something (<c>PATCH</c>).</summary>
    Patch,

    /// <summary>Removes something (<c>DELETE</c>).</summary>
    Delete,
}
