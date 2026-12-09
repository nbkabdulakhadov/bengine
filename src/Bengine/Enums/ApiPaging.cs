namespace Bengine.Enums;

/// <summary>
/// How a database limits a query to one page.
/// </summary>
public enum ApiPaging
{
    /// <summary><c>LIMIT n OFFSET m</c> (PostgreSQL, MySQL, SQLite).</summary>
    LimitOffset,

    /// <summary><c>OFFSET m ROWS FETCH NEXT n ROWS ONLY</c> (SQL Server, Oracle).</summary>
    OffsetFetch,
}
