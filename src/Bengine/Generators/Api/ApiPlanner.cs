namespace Bengine.Generators.Api;

using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Flows;
using Bengine.Generators.Sql;
using Bengine.Models;
using Bengine.Models.Flows;

/// <summary>
/// Resolves a schema's flows into an <see cref="ApiPlan"/> for one database: it
/// finds each flow's table and columns and writes the SQL its endpoint runs with
/// the same generator (and so the same quoting) that writes the schema's DDL.
/// </summary>
public static class ApiPlanner
{
    /// <summary>Plans the API of a schema whose flows are valid.</summary>
    /// <param name="schema">The schema.</param>
    /// <param name="provider">The database the API talks to.</param>
    /// <param name="placeholders">How the language's driver writes parameters.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="InvalidOperationException">A flow names a table or column the schema does not have, or does not do one thing with its table.</exception>
    public static ApiPlan Plan(DatabaseSchema schema, DatabaseProvider provider, PlaceholderStyle placeholders)
    {
        var generator = SqlGenerators.For(provider);
        var entities = new Dictionary<Table, ApiEntity>();
        var handlers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var typeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endpoints = new List<ApiEndpoint>();

        foreach (var flow in schema.Flows)
        {
            var table = FlowTables.Find(schema, flow)
                ?? throw new InvalidOperationException($"The flow '{flow.Name}' works on '{flow.Table}', which is not a table of the schema.");
            if (!entities.TryGetValue(table, out var entity))
            {
                entity = Entity(generator, table, Unique(TypeName(table.Name), typeNames));
                entities[table] = entity;
            }

            endpoints.Add(Endpoint(generator, provider, placeholders, flow, entity, Unique(Handler(flow.Name), handlers)));
        }

        var ordered = Ordered(schema.Tables);
        return new ApiPlan
        {
            Name = schema.Name,
            Provider = provider,
            Placeholders = placeholders,
            Paging = provider is DatabaseProvider.SqlServer or DatabaseProvider.Oracle ? ApiPaging.OffsetFetch : ApiPaging.LimitOffset,
            Entities = [.. schema.Tables.Where(entities.ContainsKey).Select(t => entities[t])],
            Endpoints = endpoints,
            SchemaStatements = Statements(generator, schema, ordered),
            SchemaProbe = ordered.Count == 0
                ? "SELECT 1"
                : $"SELECT 1 FROM {generator.Qualify(ordered[0].Schema, ordered[0].Name)} WHERE 1 = 0",
        };
    }

    /// <summary>Writes the placeholder of the parameter at an index.</summary>
    /// <param name="style">The driver's style.</param>
    /// <param name="index">The parameter's index, from 0.</param>
    /// <returns>The placeholder.</returns>
    public static string Placeholder(PlaceholderStyle style, int index) => style switch
    {
        PlaceholderStyle.AtNamed => $"@p{index}",
        PlaceholderStyle.ColonNamed => $":p{index}",
        PlaceholderStyle.Dollar => $"${index + 1}",
        PlaceholderStyle.Question => "?",
        PlaceholderStyle.Percent => "%s",
        _ => throw new ArgumentOutOfRangeException(nameof(style), style, "Unknown placeholder style."),
    };

    private static ApiEntity Entity(SqlGeneratorBase generator, Table table, string typeName)
    {
        var fields = table.Columns.Select((c, i) => new ApiField
        {
            Column = c,
            Quoted = generator.Quote(c.Name),
            Kind = KindOf(c.Type.DataType),
            Ordinal = i,
        }).ToList();

        return new ApiEntity
        {
            Table = table,
            TypeName = typeName,
            QualifiedName = generator.Qualify(table.Schema, table.Name),
            Fields = fields,
            Key = [.. (table.PrimaryKey?.ColumnNames ?? []).Select(k => FieldOf(fields, k, table))],
        };
    }

    private static ApiEndpoint Endpoint(
        SqlGeneratorBase generator,
        DatabaseProvider provider,
        PlaceholderStyle placeholders,
        Flow flow,
        ApiEntity entity,
        string handler)
    {
        var data = flow.Steps.SingleOrDefault(s => s.Kind is FlowStepKind.List or FlowStepKind.Find or FlowStepKind.Insert or FlowStepKind.Update or FlowStepKind.Delete)
            ?? throw new InvalidOperationException($"The flow '{flow.Name}' does not do one thing with its table.");
        var table = entity.Table;
        var match = data.Match.Select(m => new ApiCondition { Field = FieldOf(entity.Fields, m.Column, table), Value = m.Value }).ToList();
        var inputs = match
            .GroupBy(m => m.Value)
            .Select(g => new ApiInput { Value = g.Key, Field = g.First().Field })
            .ToList();
        var routeParameters = FlowRoute.Parameters(flow.Trigger.Route)
            .Select(p => inputs.FirstOrDefault(i => i.Value.Source == FlowValueSource.Route && string.Equals(i.Value.Name, p, StringComparison.OrdinalIgnoreCase))
                ?? new ApiInput { Value = FlowValue.Route(p), Field = TextField(p) })
            .ToList();
        var validate = flow.Steps.Where(s => s.Kind == FlowStepKind.Validate)
            .SelectMany(s => s.Fields)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(f => FieldOf(entity.Fields, f, table))
            .ToList();
        var body = data.Kind is FlowStepKind.Insert or FlowStepKind.Update
            ? data.Fields.Select(f => FieldOf(entity.Fields, f, table)).ToList()
            : [];
        var returned = flow.Steps.LastOrDefault(s => s.Kind == FlowStepKind.Return);

        return new ApiEndpoint
        {
            Flow = flow,
            Handler = handler,
            Entity = entity,
            Kind = data.Kind,
            RouteParameters = routeParameters,
            Inputs = inputs,
            Validate = validate,
            Body = body,
            Match = match,
            Find = data.Kind is FlowStepKind.Find or FlowStepKind.Update
                ? Statement($"SELECT {entity.SelectList} FROM {entity.QualifiedName} WHERE ", match, placeholders)
                : null,
            Delete = data.Kind == FlowStepKind.Delete
                ? Statement($"DELETE FROM {entity.QualifiedName} WHERE ", match, placeholders)
                : null,
            UpdatePrefix = data.Kind == FlowStepKind.Update ? $"UPDATE {entity.QualifiedName} SET " : null,
            Insert = data.Kind == FlowStepKind.Insert ? Insert(generator, provider, placeholders, entity, body) : null,
            List = data.Kind == FlowStepKind.List
                ? new ApiList
                {
                    Select = $"SELECT {entity.SelectList} FROM {entity.QualifiedName}",
                    Filters = [.. data.Filters.Select(f => FieldOf(entity.Fields, f, table))],
                    Sorts = [.. data.Sorts.Select(f => FieldOf(entity.Fields, f, table))],
                    DefaultOrder = string.Join(", ", (entity.Key.Count > 0 ? entity.Key : entity.Fields.Take(1)).Select(f => f.Quoted)),
                    PageSize = data.PageSize ?? CrudFlows.DefaultPageSize,
                }
                : null,
            Status = returned?.Status ?? 200,
        };
    }

    private static ApiInsert Insert(SqlGeneratorBase generator, DatabaseProvider provider, PlaceholderStyle placeholders, ApiEntity entity, IReadOnlyList<ApiField> body)
    {
        var into = $"INSERT INTO {entity.QualifiedName}";
        var select = $"SELECT {entity.SelectList} FROM {entity.QualifiedName} WHERE ";
        var identityKey = entity.Key is [{ Column.Identity.Strategy: not IdentityStrategy.None } only] ? only : null;
        var keyFromBody = entity.Key.Count > 0 && entity.Key.All(k => body.Contains(k));
        var empty = provider switch
        {
            DatabaseProvider.MySql => " () VALUES ()",
            DatabaseProvider.Oracle => $" ({entity.Fields[0].Quoted}) VALUES (DEFAULT)",
            _ => " DEFAULT VALUES",
        };

        switch (provider)
        {
            case DatabaseProvider.PostgreSql or DatabaseProvider.Sqlite:
                return new ApiInsert { Mode = ApiInsertMode.Returning, Into = into, Output = string.Empty, Returning = $" RETURNING {entity.SelectList}", Empty = empty };

            case DatabaseProvider.SqlServer:
                var output = " OUTPUT " + string.Join(", ", entity.Fields.Select(f => "INSERTED." + f.Quoted));
                return new ApiInsert { Mode = ApiInsertMode.Returning, Into = into, Output = output, Returning = string.Empty, Empty = empty };

            case DatabaseProvider.MySql when identityKey is not null:
                return new ApiInsert
                {
                    Mode = ApiInsertMode.LastInsertId,
                    Into = into,
                    Output = string.Empty,
                    Returning = string.Empty,
                    Empty = empty,
                    ReadBack = new ApiStatement { Sql = $"{select}{identityKey.Quoted} = LAST_INSERT_ID()", Parameters = [] },
                };

            case DatabaseProvider.Oracle when identityKey is not null:
                return new ApiInsert
                {
                    Mode = ApiInsertMode.ReturningInto,
                    Into = into,
                    Output = string.Empty,
                    Returning = $" RETURNING {identityKey.Quoted} INTO :key",
                    Empty = empty,
                    ReadBack = new ApiStatement
                    {
                        Sql = $"{select}{identityKey.Quoted} = {Placeholder(placeholders, 0)}",
                        Parameters = [new ApiParameter { Field = identityKey }],
                    },
                    ReturnedKey = identityKey,
                };

            case DatabaseProvider.MySql or DatabaseProvider.Oracle when keyFromBody:
                return new ApiInsert
                {
                    Mode = ApiInsertMode.ByKey,
                    Into = into,
                    Output = string.Empty,
                    Returning = string.Empty,
                    Empty = empty,
                    ReadBack = Statement(select, [.. entity.Key.Select(k => new ApiCondition { Field = k, Value = FlowValue.Body(k.Name) })], placeholders),
                };

            case DatabaseProvider.MySql or DatabaseProvider.Oracle:
                return new ApiInsert { Mode = ApiInsertMode.Echo, Into = into, Output = string.Empty, Returning = string.Empty, Empty = empty };

            default:
                throw new ArgumentOutOfRangeException(nameof(provider), provider, $"{generator.Provider} has no generated API.");
        }
    }

    private static ApiStatement Statement(string prefix, IReadOnlyList<ApiCondition> conditions, PlaceholderStyle placeholders)
    {
        var sql = new StringBuilder(prefix);
        for (var i = 0; i < conditions.Count; i++)
        {
            sql.Append(i == 0 ? string.Empty : " AND ").Append(conditions[i].Field.Quoted).Append(" = ").Append(Placeholder(placeholders, i));
        }

        return new ApiStatement
        {
            Sql = sql.ToString(),
            Parameters = [.. conditions.Select(c => new ApiParameter { Field = c.Field, Value = c.Value })],
        };
    }

    private static IReadOnlyList<string> Statements(SqlGeneratorBase generator, DatabaseSchema schema, IReadOnlyList<Table> ordered)
    {
        var statements = new List<string>();
        if (generator.Dialect.Supports(SqlDialectFeature.Sequences))
        {
            statements.AddRange(schema.Sequences.Select(generator.CreateSequence));
        }

        foreach (var table in ordered)
        {
            statements.Add(generator.CreateTable(table));
            statements.AddRange(table.Indexes.Select(i => generator.CreateIndex(table, i)));
        }

        statements.AddRange(schema.Views.Select(generator.CreateView));
        return [.. statements.Select(s => s.TrimEnd().TrimEnd(';'))];
    }

    // Tables a foreign key references come before the tables that reference them,
    // so each CREATE TABLE finds what its keys point at; a cycle keeps the schema's order.
    private static IReadOnlyList<Table> Ordered(IReadOnlyList<Table> tables)
    {
        var ordered = new List<Table>();
        var placed = new HashSet<Table>();
        var remaining = tables.ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.FirstOrDefault(t => t.ForeignKeys.All(fk =>
                string.Equals(fk.ReferencedTable, t.Name, StringComparison.OrdinalIgnoreCase)
                || placed.Any(p => string.Equals(p.Name, fk.ReferencedTable, StringComparison.OrdinalIgnoreCase))
                || !tables.Any(o => string.Equals(o.Name, fk.ReferencedTable, StringComparison.OrdinalIgnoreCase))))
                ?? remaining[0];
            ordered.Add(ready);
            placed.Add(ready);
            remaining.Remove(ready);
        }

        return ordered;
    }

    private static ApiField FieldOf(IReadOnlyList<ApiField> fields, string name, Table table) =>
        fields.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"'{name}' is not a column of '{table.Name}'.");

    private static ApiField TextField(string name) => new()
    {
        Column = new Column { Name = name, Type = Models.Options.ColumnTypeOptions.Of(DbDataType.Text) },
        Quoted = name,
        Kind = ApiValueKind.String,
        Ordinal = -1,
    };

    private static ApiValueKind KindOf(DbDataType type) => type switch
    {
        DbDataType.Boolean => ApiValueKind.Boolean,
        DbDataType.TinyInt or DbDataType.SmallInt or DbDataType.Integer or DbDataType.BigInt => ApiValueKind.Integer,
        DbDataType.Decimal => ApiValueKind.Decimal,
        DbDataType.Real or DbDataType.Double => ApiValueKind.Float,
        DbDataType.Binary or DbDataType.VarBinary or DbDataType.Blob => ApiValueKind.Binary,
        DbDataType.Date => ApiValueKind.Date,
        DbDataType.Time => ApiValueKind.Time,
        DbDataType.Timestamp => ApiValueKind.DateTime,
        DbDataType.TimestampTz => ApiValueKind.DateTimeOffset,
        DbDataType.Uuid => ApiValueKind.Uuid,
        DbDataType.Json or DbDataType.JsonBinary => ApiValueKind.Json,
        _ => ApiValueKind.String,
    };

    private static string TypeName(string table)
    {
        var name = table.ToPascalCase();
        name = new string([.. name.Where(char.IsAsciiLetterOrDigit)]);
        return name.Length == 0 || char.IsAsciiDigit(name[0]) ? "T" + name : name;
    }

    private static string Handler(string flow)
    {
        var words = new string([.. flow.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]).ToSnakeCase();
        return words.Length == 0 || char.IsAsciiDigit(words[0]) ? "flow_" + words : words;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var i = 2; !taken.Add(candidate); i++)
        {
            candidate = $"{name}{(name.Contains('_') ? "_" : string.Empty)}{i}";
        }

        return candidate;
    }
}

/// <summary>
/// The DDL generator of each database.
/// </summary>
public static class SqlGenerators
{
    /// <summary>Gets the generator of a database.</summary>
    /// <param name="provider">The database.</param>
    /// <returns>The generator.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The database has no SQL generator (MongoDB).</exception>
    public static SqlGeneratorBase For(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.PostgreSql => new PostgreSqlGenerator(),
        DatabaseProvider.SqlServer => new SqlServerGenerator(),
        DatabaseProvider.MySql => new MySqlGenerator(),
        DatabaseProvider.Sqlite => new SqliteGenerator(),
        DatabaseProvider.Oracle => new OracleGenerator(),
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "The database has no SQL generator."),
    };
}
