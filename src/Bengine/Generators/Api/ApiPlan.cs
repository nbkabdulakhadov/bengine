namespace Bengine.Generators.Api;

using Bengine.Enums;
using Bengine.Flows;
using Bengine.Models;
using Bengine.Models.Flows;
using Bengine.Models.Options.Validation;

/// <summary>
/// A schema's flows resolved for one database: tables, columns, and the SQL each
/// endpoint runs, ready for a language to write out. Every language generates from
/// the same plan, so every language's API behaves the same.
/// </summary>
public sealed class ApiPlan
{
    /// <summary>Gets the schema's name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the database the API talks to.</summary>
    public required DatabaseProvider Provider { get; init; }

    /// <summary>Gets how the statements write their parameters.</summary>
    public required PlaceholderStyle Placeholders { get; init; }

    /// <summary>Gets how a list query is limited to a page.</summary>
    public required ApiPaging Paging { get; init; }

    /// <summary>Gets the tables the endpoints use, in the schema's order.</summary>
    public required IReadOnlyList<ApiEntity> Entities { get; init; }

    /// <summary>Gets the endpoints, one per flow, in the schema's order.</summary>
    public required IReadOnlyList<ApiEndpoint> Endpoints { get; init; }

    /// <summary>Gets the statements that create the schema's tables, indexes, sequences, and views, each without a trailing <c>;</c>.</summary>
    public required IReadOnlyList<string> SchemaStatements { get; init; }

    /// <summary>Gets a query that fails when the schema has not been created yet (it reads no rows from the first table).</summary>
    public required string SchemaProbe { get; init; }
}

/// <summary>
/// A table an API works on.
/// </summary>
public sealed class ApiEntity
{
    /// <summary>Gets the table.</summary>
    public required Table Table { get; init; }

    /// <summary>Gets the name a language gives the table's record type (<c>order_items</c> → <c>OrderItems</c>).</summary>
    public required string TypeName { get; init; }

    /// <summary>Gets the table's name, quoted and qualified for the database.</summary>
    public required string QualifiedName { get; init; }

    /// <summary>Gets the table's columns, in order. Queries select them in this order, so a row is read by position.</summary>
    public required IReadOnlyList<ApiField> Fields { get; init; }

    /// <summary>Gets the columns of the primary key, in key order; empty without one.</summary>
    public required IReadOnlyList<ApiField> Key { get; init; }

    /// <summary>Gets the quoted columns, comma-separated, in <see cref="Fields"/> order.</summary>
    public string SelectList => string.Join(", ", Fields.Select(f => f.Quoted));
}

/// <summary>
/// A column as an API reads and writes it: its JSON key is the column's name.
/// </summary>
public sealed class ApiField
{
    /// <summary>Gets the column.</summary>
    public required Column Column { get; init; }

    /// <summary>Gets the column's name, quoted for the database.</summary>
    public required string Quoted { get; init; }

    /// <summary>Gets how the value travels in JSON.</summary>
    public required ApiValueKind Kind { get; init; }

    /// <summary>Gets the column's position in its table (and in every select list).</summary>
    public required int Ordinal { get; init; }

    /// <summary>Gets the column's name: the JSON key, the body field, and the query parameter.</summary>
    public string Name => Column.Name;

    /// <summary>Gets a value indicating whether the column takes <c>NULL</c>.</summary>
    public bool Nullable => Column.IsNullable;

    /// <summary>Gets a value indicating whether the database gives the value (an identity or a computed column).</summary>
    public bool ReadOnly => !CrudFlows.IsWritable(Column);

    /// <summary>Gets a value indicating whether a request must give a value: <c>NOT NULL</c>, without a default, and not given by the database.</summary>
    public bool Required => !Column.IsNullable && Column.Default.Kind == DefaultValueKind.None && !ReadOnly;

    /// <summary>Gets the most characters a string value may hold, or <c>null</c> without a limit.</summary>
    public int? MaxLength => Kind == ApiValueKind.String && Column.Type.DataType is DbDataType.Char or DbDataType.VarChar
        ? Column.Type.Length
        : null;

    /// <summary>Gets the column's validation rules.</summary>
    public ColumnValidation Validation => Column.Validation;
}

/// <summary>
/// A statement with its parameters, numbered from 0 in the plan's <see cref="PlaceholderStyle"/>.
/// </summary>
public sealed class ApiStatement
{
    /// <summary>Gets the SQL text.</summary>
    public required string Sql { get; init; }

    /// <summary>Gets the parameters, in placeholder order.</summary>
    public required IReadOnlyList<ApiParameter> Parameters { get; init; }
}

/// <summary>
/// A statement parameter: a value of the request, typed by the column it is compared with or written to.
/// </summary>
public sealed class ApiParameter
{
    /// <summary>Gets the column whose type the value has.</summary>
    public required ApiField Field { get; init; }

    /// <summary>Gets where the request gives the value, or <c>null</c> for the key an Oracle insert returned.</summary>
    public FlowValue? Value { get; init; }
}

/// <summary>
/// A condition of the rows a step works on: the column equals a value of the request.
/// </summary>
public sealed class ApiCondition
{
    /// <summary>Gets the column.</summary>
    public required ApiField Field { get; init; }

    /// <summary>Gets where the request gives the value.</summary>
    public required FlowValue Value { get; init; }
}

/// <summary>
/// A value an endpoint reads from the request before its steps run: a route
/// parameter, a query parameter, or a body field, typed by its column.
/// </summary>
public sealed class ApiInput
{
    /// <summary>Gets where the value comes from.</summary>
    public required FlowValue Value { get; init; }

    /// <summary>Gets the column whose type the value has.</summary>
    public required ApiField Field { get; init; }
}

/// <summary>
/// How a list endpoint pages, filters, and sorts.
/// </summary>
public sealed class ApiList
{
    /// <summary>Gets <c>SELECT … FROM …</c>, to which the filters, order, and page are added.</summary>
    public required string Select { get; init; }

    /// <summary>Gets the columns the query string may filter on, by equality, each by its name.</summary>
    public required IReadOnlyList<ApiField> Filters { get; init; }

    /// <summary>Gets the columns <c>?sort=</c> may name (<c>-name</c> sorts descending).</summary>
    public required IReadOnlyList<ApiField> Sorts { get; init; }

    /// <summary>Gets the order when the request gives none: the key, or the first column without one (quoted, comma-separated).</summary>
    public required string DefaultOrder { get; init; }

    /// <summary>Gets the page size when the request gives none.</summary>
    public required int PageSize { get; init; }
}

/// <summary>
/// How an insert endpoint writes its row and reads it back. The column list is
/// built from the fields the body has, so a field it lacks keeps its default.
/// </summary>
public sealed class ApiInsert
{
    /// <summary>Gets how the row is read back.</summary>
    public required ApiInsertMode Mode { get; init; }

    /// <summary>Gets <c>INSERT INTO table</c>.</summary>
    public required string Into { get; init; }

    /// <summary>Gets what goes between the column list and <c>VALUES</c> (SQL Server's <c>OUTPUT INSERTED.…</c>), with a leading space, or empty.</summary>
    public required string Output { get; init; }

    /// <summary>Gets what ends the statement (<c>RETURNING …</c>, Oracle's <c>RETURNING key INTO :key</c>), with a leading space, or empty.</summary>
    public required string Returning { get; init; }

    /// <summary>Gets what follows <see cref="Into"/> (and <see cref="Output"/>) when the body has no fields at all, with a leading space.</summary>
    public required string Empty { get; init; }

    /// <summary>Gets the query that reads the row back, for the modes that need one; otherwise <c>null</c>.</summary>
    public ApiStatement? ReadBack { get; init; }

    /// <summary>Gets the key column an Oracle insert returns into the <c>key</c> output parameter, or <c>null</c>.</summary>
    public ApiField? ReturnedKey { get; init; }
}

/// <summary>
/// One flow as an HTTP endpoint.
/// </summary>
public sealed class ApiEndpoint
{
    /// <summary>Gets the flow.</summary>
    public required Flow Flow { get; init; }

    /// <summary>Gets the flow's name as words for an identifier (<c>users.create</c> → <c>users_create</c>), unique in the plan.</summary>
    public required string Handler { get; init; }

    /// <summary>Gets the HTTP method.</summary>
    public HttpVerb Method => Flow.Trigger.Method;

    /// <summary>Gets the route.</summary>
    public string Route => Flow.Trigger.Route;

    /// <summary>Gets the table.</summary>
    public required ApiEntity Entity { get; init; }

    /// <summary>Gets what the endpoint does with the table.</summary>
    public required FlowStepKind Kind { get; init; }

    /// <summary>Gets the route parameters with the column each is compared with (a parameter compared with none is a string).</summary>
    public required IReadOnlyList<ApiInput> RouteParameters { get; init; }

    /// <summary>Gets the values the endpoint takes from the route, query string, and body for its match, in order.</summary>
    public required IReadOnlyList<ApiInput> Inputs { get; init; }

    /// <summary>Gets the body fields a Validate step checks (none without one).</summary>
    public required IReadOnlyList<ApiField> Validate { get; init; }

    /// <summary>Gets the body fields an Insert or Update writes.</summary>
    public required IReadOnlyList<ApiField> Body { get; init; }

    /// <summary>Gets the conditions of a Find, Update, or Delete.</summary>
    public required IReadOnlyList<ApiCondition> Match { get; init; }

    /// <summary>Gets the query a Find runs, and an Update reads its row back with (match parameters from 0); otherwise <c>null</c>.</summary>
    public ApiStatement? Find { get; init; }

    /// <summary>Gets the statement a Delete runs; otherwise <c>null</c>.</summary>
    public ApiStatement? Delete { get; init; }

    /// <summary>Gets <c>UPDATE table SET </c> for an Update, to which the set list and the match are added; otherwise <c>null</c>.</summary>
    public string? UpdatePrefix { get; init; }

    /// <summary>Gets how an Insert writes and reads back; otherwise <c>null</c>.</summary>
    public ApiInsert? Insert { get; init; }

    /// <summary>Gets how a List pages, filters, and sorts; otherwise <c>null</c>.</summary>
    public ApiList? List { get; init; }

    /// <summary>Gets the HTTP status of the answer.</summary>
    public required int Status { get; init; }
}
