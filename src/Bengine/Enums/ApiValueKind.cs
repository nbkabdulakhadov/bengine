namespace Bengine.Enums;

/// <summary>
/// How a column's value travels in a generated API's JSON, the same in every
/// language: the contract a client can rely on whichever language the API is in.
/// </summary>
public enum ApiValueKind
{
    /// <summary>A JSON string (<c>Char</c>, <c>VarChar</c>, <c>Text</c>, <c>Xml</c>).</summary>
    String,

    /// <summary>A JSON integer (<c>TinyInt</c> to <c>BigInt</c>).</summary>
    Integer,

    /// <summary>A JSON number kept exact by the API (<c>Decimal</c>).</summary>
    Decimal,

    /// <summary>A JSON number (<c>Real</c>, <c>Double</c>).</summary>
    Float,

    /// <summary>A JSON <c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>A string <c>YYYY-MM-DD</c>.</summary>
    Date,

    /// <summary>A string <c>HH:MM:SS</c>, with fractions of a second when there are any.</summary>
    Time,

    /// <summary>A string <c>YYYY-MM-DDTHH:MM:SS</c> without an offset (<c>Timestamp</c>).</summary>
    DateTime,

    /// <summary>A string <c>YYYY-MM-DDTHH:MM:SS+HH:MM</c> (<c>TimestampTz</c>).</summary>
    DateTimeOffset,

    /// <summary>A string holding a UUID.</summary>
    Uuid,

    /// <summary>A base64 string (<c>Binary</c>, <c>VarBinary</c>, <c>Blob</c>).</summary>
    Binary,

    /// <summary>Any JSON value, stored as its text (<c>Json</c>, <c>JsonBinary</c>).</summary>
    Json,
}
