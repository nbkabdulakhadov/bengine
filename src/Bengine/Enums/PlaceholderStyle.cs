namespace Bengine.Enums;

/// <summary>
/// How a database driver writes a statement's parameters. Parameters are numbered
/// from 0 in the order they appear, each occurrence a parameter of its own.
/// </summary>
public enum PlaceholderStyle
{
    /// <summary><c>@p0</c>, <c>@p1</c>, … (ADO.NET, SQL Server drivers).</summary>
    AtNamed,

    /// <summary><c>:p0</c>, <c>:p1</c>, … (Oracle drivers).</summary>
    ColonNamed,

    /// <summary><c>$1</c>, <c>$2</c>, … (PostgreSQL drivers).</summary>
    Dollar,

    /// <summary><c>?</c> for each (JDBC style: MySQL, SQLite, PDO).</summary>
    Question,

    /// <summary><c>%s</c> for each (Python DB-API <c>format</c> style).</summary>
    Percent,
}
