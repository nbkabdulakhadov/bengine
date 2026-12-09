namespace Bengine.Flows;

using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Models;
using Bengine.Models.Flows;

/// <summary>
/// Builds the five flows of a table's CRUD API — list, get, create, update, and
/// delete — as ordinary flows made of steps, so they can be edited like any other.
/// A table without a primary key gets only list and create, since nothing else can
/// name one of its rows.
/// </summary>
public static class CrudFlows
{
    /// <summary>The page size a generated list starts with.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Builds the CRUD flows of a table.</summary>
    /// <param name="table">The table.</param>
    /// <returns>The flows, in the order list, get, create, update, delete.</returns>
    public static IReadOnlyList<Flow> For(Table table)
    {
        var resource = "/" + table.Name.ToSnakeCase().Replace('_', '-');
        var key = table.PrimaryKey?.ColumnNames ?? [];
        var itemRoute = resource + string.Concat(key.Select(k => "/{" + k + "}"));
        var match = key.Select(k => new FlowMatch { Column = k, Value = FlowValue.Route(k) }).ToList();
        var writable = table.Columns.Where(IsWritable).Select(c => c.Name).ToList();
        var updatable = writable.Where(c => !key.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        var searchable = table.Columns.Where(IsSearchable).Select(c => c.Name).ToList();

        var flows = new List<Flow>
        {
            Create(table, "list", HttpVerb.Get, resource,
            [
                new FlowStep
                {
                    Kind = FlowStepKind.List,
                    Filters = searchable,
                    Sorts = searchable,
                    PageSize = DefaultPageSize,
                },
                Return(200),
            ]),
        };

        if (key.Count > 0)
        {
            flows.Add(Create(table, "get", HttpVerb.Get, itemRoute,
            [
                new FlowStep { Kind = FlowStepKind.Find, Match = match },
                Return(200),
            ]));
        }

        flows.Add(Create(table, "create", HttpVerb.Post, resource,
        [
            new FlowStep { Kind = FlowStepKind.Validate, Fields = writable },
            new FlowStep { Kind = FlowStepKind.Insert, Fields = writable },
            Return(201),
        ]));

        if (key.Count > 0)
        {
            if (updatable.Count > 0)
            {
                flows.Add(Create(table, "update", HttpVerb.Put, itemRoute,
                [
                    new FlowStep { Kind = FlowStepKind.Validate, Fields = updatable },
                    new FlowStep { Kind = FlowStepKind.Update, Fields = updatable, Match = match },
                    Return(200),
                ]));
            }

            flows.Add(Create(table, "delete", HttpVerb.Delete, itemRoute,
            [
                new FlowStep { Kind = FlowStepKind.Delete, Match = match },
                Return(204),
            ]));
        }

        return flows;
    }

    /// <summary>Gets a value indicating whether a request can write the column: it is neither an identity nor computed.</summary>
    /// <param name="column">The column.</param>
    /// <returns><c>true</c> when a value for it can be inserted or updated.</returns>
    public static bool IsWritable(Column column) =>
        column.Identity.Strategy == IdentityStrategy.None && !column.IsGenerated;

    /// <summary>
    /// Gets a value indicating whether a list can filter and sort on the column in
    /// every database: not binary, JSON, XML, or unbounded text, which some databases
    /// store as LOBs that cannot be compared or ordered (Oracle's CLOB).
    /// </summary>
    /// <param name="column">The column.</param>
    /// <returns><c>true</c> when it can be filtered and sorted on.</returns>
    public static bool IsSearchable(Column column) => column.Type.DataType is not (
        DbDataType.Text or DbDataType.Binary or DbDataType.VarBinary or DbDataType.Blob
        or DbDataType.Json or DbDataType.JsonBinary or DbDataType.Xml);

    private static Flow Create(Table table, string action, HttpVerb method, string route, IReadOnlyList<FlowStep> steps) => new()
    {
        Name = $"{table.Name}.{action}",
        Table = table.Name,
        TableSchema = table.Schema,
        Trigger = new FlowTrigger { Method = method, Route = route },
        Steps = steps,
    };

    private static FlowStep Return(int status) => new() { Kind = FlowStepKind.Return, Status = status };
}
