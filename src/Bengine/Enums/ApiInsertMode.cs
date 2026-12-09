namespace Bengine.Enums;

/// <summary>
/// How a generated API reads back the row it inserted, which depends on what the
/// database can return from an <c>INSERT</c>.
/// </summary>
public enum ApiInsertMode
{
    /// <summary>The <c>INSERT</c> itself returns the row (<c>RETURNING</c>, SQL Server's <c>OUTPUT</c>).</summary>
    Returning,

    /// <summary>The <c>INSERT</c> runs, then the row is read by <c>LAST_INSERT_ID()</c> on the same connection (MySQL identity).</summary>
    LastInsertId,

    /// <summary>The <c>INSERT</c> returns the key into an output parameter, then the row is read by it (Oracle identity).</summary>
    ReturningInto,

    /// <summary>The <c>INSERT</c> runs, then the row is read by the key values the request gave.</summary>
    ByKey,

    /// <summary>Nothing can find the row again (no key): the API answers with the values it wrote.</summary>
    Echo,
}
