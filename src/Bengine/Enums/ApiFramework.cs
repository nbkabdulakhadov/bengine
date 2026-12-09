namespace Bengine.Enums;

/// <summary>
/// The web framework a generated API is written for.
/// </summary>
public enum ApiFramework
{
    /// <summary>ASP.NET Core minimal APIs (C#).</summary>
    AspNetCore,

    /// <summary>The standard library's <c>net/http</c> (Go).</summary>
    NetHttp,

    /// <summary>FastAPI (Python).</summary>
    FastApi,

    /// <summary>axum with sqlx (Rust).</summary>
    Axum,

    /// <summary>Express (TypeScript on Node.js).</summary>
    Express,

    /// <summary>Plain PHP with PDO, served by any PHP server.</summary>
    PlainPhp,
}
