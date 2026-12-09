namespace Bengine.Generators.Api;

using System.Globalization;
using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Models.Flows;
using Bengine.Validation;

/// <summary>
/// Generates an ASP.NET Core minimal API (.NET 10) that runs a schema's flows
/// through ADO.NET, with the driver of the database it talks to.
/// </summary>
public sealed class CSharpApiGenerator : ApiGeneratorBase
{
    /// <inheritdoc />
    public override Language Language => Language.CSharp;

    /// <inheritdoc />
    public override ApiFramework Framework => ApiFramework.AspNetCore;

    /// <inheritdoc />
    public override string Tool => "dotnet";

    /// <inheritdoc />
    public override IReadOnlyList<DatabaseProvider> Providers { get; } =
        [DatabaseProvider.PostgreSql, DatabaseProvider.SqlServer, DatabaseProvider.MySql, DatabaseProvider.Sqlite, DatabaseProvider.Oracle];

    /// <inheritdoc />
    protected override PlaceholderStyle PlaceholdersFor(DatabaseProvider provider) =>
        provider == DatabaseProvider.Oracle ? PlaceholderStyle.ColonNamed : PlaceholderStyle.AtNamed;

    /// <inheritdoc />
    protected override IReadOnlyList<ProjectCommand> Setup(ApiPlan plan, string name) =>
        [new ProjectCommand { Program = "dotnet", Arguments = ["build", "-c", "Release", "--nologo"] }];

    /// <inheritdoc />
    protected override ProjectCommand Start(ApiPlan plan, string name) =>
        new() { Program = "dotnet", Arguments = [$"bin/Release/net10.0/{Namespace(name)}.dll"] };

    /// <inheritdoc />
    protected override IEnumerable<ProjectFile> Render(ApiPlan plan, string name)
    {
        var ns = Namespace(name);
        yield return File($"{ns}.csproj", Csproj(plan, ns));
        yield return File("Program.cs", ProgramFile.Replace("__NS__", ns));
        yield return File("Values.cs", ValuesFile.Replace("__NS__", ns));
        yield return File("Http.cs", HttpFile.Replace("__NS__", ns));
        yield return File("Db.cs", Db(plan, ns));
        yield return File("Models.cs", Models(plan, ns));
        yield return File("Endpoints.cs", Endpoints(plan, ns));
    }

    private static ProjectFile File(string path, string content) => new() { Path = path, Content = content };

    private static string Namespace(string name) => name.ToPascalCase();

    private static string Csproj(ApiPlan plan, string ns)
    {
        var (package, version) = plan.Provider switch
        {
            DatabaseProvider.PostgreSql => ("Npgsql", "10.0.4"),
            DatabaseProvider.SqlServer => ("Microsoft.Data.SqlClient", "7.1.2"),
            DatabaseProvider.MySql => ("MySqlConnector", "2.6.2"),
            DatabaseProvider.Oracle => ("Oracle.ManagedDataAccess.Core", "23.26.401"),
            _ => ("Microsoft.Data.Sqlite", "10.0.15"),
        };

        return $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RootNamespace>{ns}</RootNamespace>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="{package}" Version="{version}" />
              </ItemGroup>

            </Project>

            """;
    }

    private static string Db(ApiPlan plan, string ns)
    {
        var p = plan.Provider;
        var (usingDriver, connection, build) = p switch
        {
            DatabaseProvider.PostgreSql => ("Npgsql", "NpgsqlConnection", """
                new NpgsqlConnectionStringBuilder
                    {
                        Host = Env("DB_HOST", "localhost"),
                        Port = int.Parse(Env("DB_PORT", "5432")),
                        Database = Env("DB_NAME", "postgres"),
                        Username = Env("DB_USER", "postgres"),
                        Password = Env("DB_PASSWORD", string.Empty),
                    }.ConnectionString
                """),
            DatabaseProvider.SqlServer => ("Microsoft.Data.SqlClient", "SqlConnection", """
                new SqlConnectionStringBuilder
                    {
                        DataSource = $"{Env("DB_HOST", "localhost")},{Env("DB_PORT", "1433")}",
                        InitialCatalog = Env("DB_NAME", "master"),
                        UserID = Env("DB_USER", "sa"),
                        Password = Env("DB_PASSWORD", string.Empty),
                        TrustServerCertificate = true,
                    }.ConnectionString
                """),
            DatabaseProvider.MySql => ("MySqlConnector", "MySqlConnection", """
                new MySqlConnectionStringBuilder
                    {
                        Server = Env("DB_HOST", "localhost"),
                        Port = uint.Parse(Env("DB_PORT", "3306")),
                        Database = Env("DB_NAME", string.Empty),
                        UserID = Env("DB_USER", "root"),
                        Password = Env("DB_PASSWORD", string.Empty),
                    }.ConnectionString
                """),
            DatabaseProvider.Oracle => ("Oracle.ManagedDataAccess.Client", "OracleConnection", """
                new OracleConnectionStringBuilder
                    {
                        DataSource = $"{Env("DB_HOST", "localhost")}:{Env("DB_PORT", "1521")}/{Env("DB_NAME", "FREEPDB1")}",
                        UserID = Env("DB_USER", "system"),
                        Password = Env("DB_PASSWORD", string.Empty),
                    }.ConnectionString
                """),
            _ => ("Microsoft.Data.Sqlite", "SqliteConnection", """
                new SqliteConnectionStringBuilder
                    {
                        DataSource = Env("DB_PATH", "app.db"),
                        ForeignKeys = true,
                    }.ConnectionString
                """),
        };

        var adapt = p switch
        {
            DatabaseProvider.PostgreSql => """
                System.DateTimeOffset offset => offset.ToUniversalTime(),
                """,
            DatabaseProvider.Sqlite => """
                Guid uuid => uuid.ToString(),
                """,
            DatabaseProvider.Oracle => """
                bool flag => flag ? 1 : 0,
                        Guid uuid => uuid.ToByteArray(bigEndian: true),
                        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
                        TimeOnly time => time.ToTimeSpan(),
                """,
            _ => string.Empty,
        };

        var typing = p switch
        {
            DatabaseProvider.PostgreSql => """
                if (field.Kind == Kind.Json && parameter is NpgsqlParameter json)
                        {
                            json.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Jsonb;
                        }
                """,
            DatabaseProvider.Oracle => """
                if (parameter is OracleParameter oracle && value is string { Length: > 2000 })
                        {
                            oracle.OracleDbType = OracleDbType.Clob;
                        }
                """,
            _ => string.Empty,
        };

        var conflict = p switch
        {
            DatabaseProvider.PostgreSql => "ex is PostgresException postgres && postgres.SqlState.StartsWith(\"23\", StringComparison.Ordinal)",
            DatabaseProvider.SqlServer => "ex is SqlException { Number: 2627 or 2601 or 547 or 515 }",
            DatabaseProvider.MySql => "ex is MySqlException { Number: 1062 or 1451 or 1452 or 1048 or 1364 }",
            DatabaseProvider.Oracle => "ex is OracleException { Number: 1 or 2291 or 2292 or 1400 }",
            _ => "ex is SqliteException { SqliteErrorCode: 19 }",
        };

        var page = plan.Paging == ApiPaging.OffsetFetch
            ? "$\" OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY\""
            : "$\" LIMIT {limit} OFFSET {offset}\"";
        var prefix = p == DatabaseProvider.Oracle ? "p" : "@p";
        var bindByName = p == DatabaseProvider.Oracle ? "((OracleCommand)command).BindByName = true;\n        " : string.Empty;
        var schema = string.Join(",\n        ", plan.SchemaStatements.Select(Lit));
        return $$"""
            namespace {{ns}};

            using System.Data;
            using System.Data.Common;
            using {{usingDriver}};

            /// <summary>Opens connections to the database and runs statements on it.</summary>
            public static class Db
            {
                private static readonly string[] Schema =
                [
                    {{schema}}
                ];

                private const string Probe = {{Lit(plan.SchemaProbe)}};

                /// <summary>Gets the connection string, from the DB_* environment variables.</summary>
                public static string ConnectionString { get; } = {{build}};

                /// <summary>Opens a connection.</summary>
                public static async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
                {
                    var connection = new {{connection}}(ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    return connection;
                }

                /// <summary>Gets the placeholder of the parameter at an index.</summary>
                public static string Placeholder(int index) => "{{(p == DatabaseProvider.Oracle ? ":" : "@")}}p" + index;

                /// <summary>Limits a query to a page.</summary>
                public static string Page(long limit, long offset) => {{page}};

                /// <summary>Creates a command with its parameters, named p0, p1, … in order.</summary>
                public static DbCommand Command(DbConnection connection, string sql, IEnumerable<(Field Field, object? Value)> parameters)
                {
                    var command = connection.CreateCommand();
                    command.CommandText = sql;
                    {{bindByName}}var index = 0;
                    foreach (var (field, value) in parameters)
                    {
                        Add(command, "{{prefix}}" + index++, field, value);
                    }

                    return command;
                }

                /// <summary>Adds a parameter, converting the value to what the driver writes for the field's kind.</summary>
                public static void Add(DbCommand command, string name, Field field, object? value)
                {
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = Adapt(value) ?? DBNull.Value;
                    {{typing}}
                    command.Parameters.Add(parameter);
                }

                /// <summary>Gets a value indicating whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL).</summary>
                public static bool IsConflict(DbException ex) => {{conflict}};

                /// <summary>Creates the schema when its first table is missing, unless DB_INIT is 0.</summary>
                public static async Task InitializeAsync()
                {
                    if (Env("DB_INIT", "1") == "0")
                    {
                        return;
                    }

                    await using var connection = await OpenAsync(CancellationToken.None);
                    try
                    {
                        await using var probe = connection.CreateCommand();
                        probe.CommandText = Probe;
                        await probe.ExecuteNonQueryAsync();
                        return;
                    }
                    catch (DbException)
                    {
                    }

                    foreach (var statement in Schema)
                    {
                        await using var command = connection.CreateCommand();
                        command.CommandText = statement;
                        await command.ExecuteNonQueryAsync();
                    }
                }

                private static object? Adapt(object? value) => value switch
                {
                    {{adapt}}
                    _ => value,
                };

                private static string Env(string name, string fallback) =>
                    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
            }

            """;
    }

    private static string Models(ApiPlan plan, string ns)
    {
        var text = new StringBuilder();
        text.AppendLine($"namespace {ns};").AppendLine();
        text.AppendLine("using System.Data.Common;");
        text.AppendLine("using System.Globalization;");
        text.AppendLine("using System.Text.Json.Nodes;");
        text.AppendLine("using System.Text.Json.Serialization;").AppendLine();

        foreach (var entity in plan.Entities)
        {
            var members = Members(entity);
            text.AppendLine($"/// <summary>A row of {Xml(entity.Table.Name)}.</summary>");
            text.AppendLine($"public sealed record {entity.TypeName}(");
            text.AppendLine(string.Join(",\n", entity.Fields.Select((f, i) =>
                $"    [property: JsonPropertyName({Lit(f.Name)})] {ClrType(f)} {members[i]}")) + ");");
            text.AppendLine();

            text.AppendLine($"/// <summary>The columns of {Xml(entity.Table.Name)} as requests read and write them.</summary>");
            text.AppendLine($"public static class {entity.TypeName}Fields");
            text.AppendLine("{");
            for (var i = 0; i < entity.Fields.Count; i++)
            {
                text.AppendLine($"    public static readonly Field {members[i]} = {FieldDefinition(entity.Fields[i])};");
                if (i < entity.Fields.Count - 1)
                {
                    text.AppendLine();
                }
            }

            text.AppendLine("}").AppendLine();
        }

        text.AppendLine("/// <summary>Reads rows, column by column in select-list order.</summary>");
        text.AppendLine("public static class Rows");
        text.AppendLine("{");
        foreach (var entity in plan.Entities)
        {
            text.AppendLine($"    public static {entity.TypeName} Read{entity.TypeName}(DbDataReader r) => new(");
            text.AppendLine(string.Join(",\n", entity.Fields.Select(f => "        " + ReadValue(f))) + ");");
            text.AppendLine();
        }

        text.Length -= Environment.NewLine.Length;
        text.AppendLine("}");
        return text.ToString();
    }

    private static string Endpoints(ApiPlan plan, string ns)
    {
        var text = new StringBuilder();
        text.AppendLine($"namespace {ns};").AppendLine();
        text.AppendLine("using System.Data;");
        text.AppendLine("using System.Data.Common;").AppendLine();
        text.AppendLine("/// <summary>The schema's flows, one endpoint each.</summary>");
        text.AppendLine("public static class Endpoints");
        text.AppendLine("{");
        text.AppendLine("    /// <summary>Maps the endpoints.</summary>");
        text.AppendLine("    public static void Map(WebApplication app)");
        text.AppendLine("    {");
        foreach (var endpoint in plan.Endpoints)
        {
            text.AppendLine($"        app.Map{endpoint.Method}({Lit(endpoint.Route)}, Handle({Method(endpoint)}));");
        }

        text.AppendLine("    }");
        text.AppendLine();
        text.AppendLine("    // A Func, not a RequestDelegate, so the endpoint writes the IResult its handler returns.");
        text.AppendLine("    private static Func<HttpContext, Task<IResult>> Handle(Func<HttpContext, Task<IResult>> handler) =>");
        text.AppendLine("        http => Http.Guard(() => handler(http));");

        foreach (var endpoint in plan.Endpoints)
        {
            text.AppendLine();
            Handler(text, plan, endpoint);
        }

        text.AppendLine("}");
        return text.ToString();
    }

    private static void Handler(StringBuilder text, ApiPlan plan, ApiEndpoint endpoint)
    {
        var fields = endpoint.Entity.TypeName + "Fields";
        var members = Members(endpoint.Entity);
        string FieldRef(ApiField field) => $"{fields}.{members[field.Ordinal]}";
        var reads = endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Body);

        text.AppendLine($"    /// <summary>{Xml(endpoint.Flow.Name)}: {endpoint.Method.ToString().ToUpperInvariant()} {Xml(endpoint.Route)}.</summary>");
        text.AppendLine($"    private static async Task<IResult> {Method(endpoint)}(HttpContext http)");
        text.AppendLine("    {");
        text.AppendLine("        var errors = new Errors();");
        if (reads)
        {
            text.AppendLine("        var body = await Http.BodyAsync(http);");
            text.AppendLine("        if (body.Error is { } bad)");
            text.AppendLine("        {");
            text.AppendLine("            return bad;");
            text.AppendLine("        }");
            text.AppendLine();
        }

        var inputs = new Dictionary<FlowValue, string>();
        foreach (var input in endpoint.Inputs)
        {
            var variable = "input" + inputs.Count;
            inputs[input.Value] = variable;
            var reader = input.Value.Source switch
            {
                FlowValueSource.Route => $"Http.Route(http, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errors)",
                FlowValueSource.Query => $"Http.Query(http, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errors)",
                _ => $"Http.Body(body.Root, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errors)",
            };
            text.AppendLine($"        var {variable} = {reader};");
        }

        string Parameters(ApiStatement statement, string? key = null) =>
            "[" + string.Join(", ", statement.Parameters.Select(p => $"({FieldRef(p.Field)}, {(p.Value is null ? key : inputs.GetValueOrDefault(p.Value, "null"))})")) + "]";

        var written = "[" + string.Join(", ", endpoint.Body.Select(FieldRef)) + "]";
        var validated = "[" + string.Join(", ", endpoint.Validate.Select(FieldRef)) + "]";
        var read = $"Rows.Read{endpoint.Entity.TypeName}";
        var status = endpoint.Status;

        switch (endpoint.Kind)
        {
            case FlowStepKind.List:
                var list = endpoint.List!;
                text.AppendLine($"        Field[] filters = [{string.Join(", ", list.Filters.Select(FieldRef))}];");
                text.AppendLine($"        Field[] sorts = [{string.Join(", ", list.Sorts.Select(FieldRef))}];");
                text.AppendLine("        var page = Http.Number(http, \"page\", 1, int.MaxValue, errors);");
                text.AppendLine($"        var size = Http.Number(http, \"pageSize\", {list.PageSize}, {FlowValidator.MaxPageSize}, errors);");
                text.AppendLine("        var where = new List<string>();");
                text.AppendLine("        var parameters = new List<(Field Field, object? Value)>();");
                text.AppendLine("        foreach (var filter in filters)");
                text.AppendLine("        {");
                text.AppendLine("            if (http.Request.Query.ContainsKey(filter.Name))");
                text.AppendLine("            {");
                text.AppendLine("                where.Add($\"{filter.Column} = {Db.Placeholder(parameters.Count)}\");");
                text.AppendLine("                parameters.Add((filter, Http.Query(http, filter.Name, filter, errors)));");
                text.AppendLine("            }");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        var order = Http.Order(http, sorts, {Lit(list.DefaultOrder)}, errors);");
                text.AppendLine("        if (errors.Any)");
                text.AppendLine("        {");
                text.AppendLine("            return errors.Result();");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        var sql = {Lit(list.Select)}");
                text.AppendLine("            + (where.Count > 0 ? \" WHERE \" + string.Join(\" AND \", where) : string.Empty)");
                text.AppendLine("            + \" ORDER BY \" + order");
                text.AppendLine("            + Db.Page(size + 1L, (page - 1L) * size);");
                text.AppendLine("        await using var connection = await Db.OpenAsync(http.RequestAborted);");
                text.AppendLine("        await using var command = Db.Command(connection, sql, parameters);");
                text.AppendLine("        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);");
                text.AppendLine($"        var items = new List<{endpoint.Entity.TypeName}>();");
                text.AppendLine("        while (items.Count <= size && await reader.ReadAsync(http.RequestAborted))");
                text.AppendLine("        {");
                text.AppendLine($"            items.Add({read}(reader));");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine("        var hasMore = items.Count > size;");
                text.AppendLine("        if (hasMore)");
                text.AppendLine("        {");
                text.AppendLine("            items.RemoveAt(items.Count - 1);");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        return Http.Answer(new {{ items, page, pageSize = size, hasMore }}, {status});");
                break;

            case FlowStepKind.Find:
                Errors(text);
                text.AppendLine("        await using var connection = await Db.OpenAsync(http.RequestAborted);");
                text.AppendLine($"        await using var command = Db.Command(connection, {Lit(endpoint.Find!.Sql)}, {Parameters(endpoint.Find)});");
                text.AppendLine("        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);");
                text.AppendLine($"        return await reader.ReadAsync(http.RequestAborted) ? Http.Answer({read}(reader), {status}) : Http.NotFound();");
                break;

            case FlowStepKind.Delete:
                Errors(text);
                text.AppendLine("        await using var connection = await Db.OpenAsync(http.RequestAborted);");
                text.AppendLine($"        await using var command = Db.Command(connection, {Lit(endpoint.Delete!.Sql)}, {Parameters(endpoint.Delete)});");
                text.AppendLine($"        return await command.ExecuteNonQueryAsync(http.RequestAborted) > 0 ? Http.Answer(null, {status}) : Http.NotFound();");
                break;

            case FlowStepKind.Update:
                text.AppendLine($"        var values = Http.Read(body.Root, {written}, {validated}, errors);");
                Errors(text);
                text.AppendLine("        if (values.Count == 0)");
                text.AppendLine("        {");
                text.AppendLine($"            return Http.Bad({Lit("The body has none of the fields this update writes: " + string.Join(", ", endpoint.Body.Select(f => f.Name)) + ".")});");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine("        var parameters = new List<(Field Field, object? Value)>(values);");
                text.AppendLine("        var set = string.Join(\", \", values.Select((v, i) => $\"{v.Field.Column} = {Db.Placeholder(i)}\"));");
                text.AppendLine("        var where = new List<string>();");
                foreach (var condition in endpoint.Match)
                {
                    text.AppendLine($"        where.Add({Lit(condition.Field.Quoted + " = ")} + Db.Placeholder(parameters.Count));");
                    text.AppendLine($"        parameters.Add(({FieldRef(condition.Field)}, {inputs[condition.Value]}));");
                }

                text.AppendLine("        await using var connection = await Db.OpenAsync(http.RequestAborted);");
                text.AppendLine("        await using (var update = Db.Command(connection, " + Lit(endpoint.UpdatePrefix!) + " + set + \" WHERE \" + string.Join(\" AND \", where), parameters))");
                text.AppendLine("        {");
                text.AppendLine("            if (await update.ExecuteNonQueryAsync(http.RequestAborted) == 0)");
                text.AppendLine("            {");
                text.AppendLine("                return Http.NotFound();");
                text.AppendLine("            }");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        await using var command = Db.Command(connection, {Lit(endpoint.Find!.Sql)}, {Parameters(endpoint.Find)});");
                text.AppendLine("        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);");
                text.AppendLine($"        return await reader.ReadAsync(http.RequestAborted) ? Http.Answer({read}(reader), {status}) : Http.NotFound();");
                break;

            case FlowStepKind.Insert:
                var insert = endpoint.Insert!;
                text.AppendLine($"        var values = Http.Read(body.Root, {written}, {validated}, errors);");
                Errors(text);
                text.AppendLine($"        var sql = {Lit(insert.Into)} + (values.Count > 0");
                text.AppendLine($"            ? \" (\" + string.Join(\", \", values.Select(v => v.Field.Column)) + {Lit(")" + insert.Output + " VALUES (")} + string.Join(\", \", values.Select((_, i) => Db.Placeholder(i))) + \")\"");
                text.AppendLine($"            : {Lit(insert.Output + insert.Empty)}) + {Lit(insert.Returning)};");
                text.AppendLine("        await using var connection = await Db.OpenAsync(http.RequestAborted);");
                text.AppendLine("        await using var command = Db.Command(connection, sql, values);");
                switch (insert.Mode)
                {
                    case ApiInsertMode.Returning:
                        text.AppendLine("        await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);");
                        text.AppendLine("        await reader.ReadAsync(http.RequestAborted);");
                        text.AppendLine($"        return Http.Answer({read}(reader), {status});");
                        break;

                    case ApiInsertMode.Echo:
                        text.AppendLine("        await command.ExecuteNonQueryAsync(http.RequestAborted);");
                        text.AppendLine($"        return Http.Answer(Http.Echo(values), {status});");
                        break;

                    default:
                        if (insert.Mode == ApiInsertMode.ReturningInto)
                        {
                            text.AppendLine("        var key = command.CreateParameter();");
                            text.AppendLine("        key.ParameterName = \"key\";");
                            text.AppendLine("        key.Direction = ParameterDirection.Output;");
                            text.AppendLine("        key.DbType = DbType.Decimal;");
                            text.AppendLine("        command.Parameters.Add(key);");
                        }

                        text.AppendLine("        await command.ExecuteNonQueryAsync(http.RequestAborted);");
                        var readBack = insert.ReadBack!;
                        var keyValue = insert.Mode == ApiInsertMode.ReturningInto ? "long.Parse(key.Value!.ToString()!)" : null;
                        var parameters = insert.Mode == ApiInsertMode.ByKey
                            ? "[" + string.Join(", ", readBack.Parameters.Select(p => $"({FieldRef(p.Field)}, values.FirstOrDefault(v => v.Field == {FieldRef(p.Field)}).Value)")) + "]"
                            : Parameters(readBack, keyValue);
                        text.AppendLine($"        await using var select = Db.Command(connection, {Lit(readBack.Sql)}, {parameters});");
                        text.AppendLine("        await using var reader = await select.ExecuteReaderAsync(http.RequestAborted);");
                        text.AppendLine($"        return await reader.ReadAsync(http.RequestAborted) ? Http.Answer({read}(reader), {status}) : Http.Answer(Http.Echo(values), {status});");
                        break;
                }

                break;
        }

        text.AppendLine("    }");
    }

    private static void Errors(StringBuilder text)
    {
        text.AppendLine("        if (errors.Any)");
        text.AppendLine("        {");
        text.AppendLine("            return errors.Result();");
        text.AppendLine("        }");
        text.AppendLine();
    }

    private static string Method(ApiEndpoint endpoint) => endpoint.Handler.ToPascalCase();

    // A member per column: PascalCase, unique, and never the record's own name.
    private static IReadOnlyList<string> Members(ApiEntity entity)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal) { entity.TypeName };
        return [.. entity.Fields.Select(f =>
        {
            var name = new string([.. f.Name.ToPascalCase().Where(char.IsAsciiLetterOrDigit)]);
            name = name.Length == 0 || char.IsAsciiDigit(name[0]) ? "Column" + name : name;
            var candidate = name;
            for (var i = 2; !taken.Add(candidate); i++)
            {
                candidate = name + i.ToString(CultureInfo.InvariantCulture);
            }

            return candidate;
        })];
    }

    private static string ClrType(ApiField field)
    {
        var type = field.Kind switch
        {
            ApiValueKind.Integer => "long",
            ApiValueKind.Decimal => "decimal",
            ApiValueKind.Float => "double",
            ApiValueKind.Boolean => "bool",
            ApiValueKind.Date => "DateOnly",
            ApiValueKind.Time => "TimeOnly",
            ApiValueKind.DateTime => "DateTime",
            ApiValueKind.DateTimeOffset => "DateTimeOffset",
            ApiValueKind.Uuid => "Guid",
            ApiValueKind.Binary => "byte[]",
            ApiValueKind.Json => "JsonNode",
            _ => "string",
        };

        return field.Nullable ? type + "?" : type;
    }

    private static string ReadValue(ApiField field)
    {
        var reader = field.Kind switch
        {
            ApiValueKind.Integer => "Integer",
            ApiValueKind.Decimal => "Decimal",
            ApiValueKind.Float => "Float",
            ApiValueKind.Boolean => "Boolean",
            ApiValueKind.Date => "Date",
            ApiValueKind.Time => "Time",
            ApiValueKind.DateTime => "Timestamp",
            ApiValueKind.DateTimeOffset => "TimestampTz",
            ApiValueKind.Uuid => "Uuid",
            ApiValueKind.Binary => "Binary",
            ApiValueKind.Json => "Json",
            _ => "Text",
        };

        var call = $"Values.{reader}(r, {field.Ordinal})";
        if (field.Nullable)
        {
            return call;
        }

        return field.Kind is ApiValueKind.String or ApiValueKind.Binary or ApiValueKind.Json ? call + "!" : call + ".GetValueOrDefault()";
    }

    private static string FieldDefinition(ApiField field)
    {
        var rules = new List<string>();
        var validation = field.Validation;
        var maxLength = (field.MaxLength, validation.String?.MaxLength) switch
        {
            (int column, int rule) => Math.Min(column, rule),
            (int column, null) => column,
            (null, int rule) => rule,
            _ => (int?)null,
        };

        if (maxLength is { } max)
        {
            rules.Add($"MaxLength = {max}");
        }

        if (validation.String is { } text)
        {
            if (text.MinLength is { } min)
            {
                rules.Add($"MinLength = {min}");
            }

            if (text.Pattern is { } pattern)
            {
                rules.Add($"Pattern = {Lit(pattern)}");
            }

            if (!text.AllowEmpty)
            {
                rules.Add("AllowEmpty = false");
            }
        }

        if (validation.Numeric is { } numeric)
        {
            if (numeric.MinValue is { } min)
            {
                rules.Add($"Min = {min.ToString(CultureInfo.InvariantCulture)}m");
            }

            if (numeric.MaxValue is { } max2)
            {
                rules.Add($"Max = {max2.ToString(CultureInfo.InvariantCulture)}m");
            }

            if (!numeric.AllowNegative)
            {
                rules.Add("AllowNegative = false");
            }
        }

        if (validation.Date is { } date)
        {
            if (date.MinValue is { } earliest)
            {
                rules.Add($"Earliest = DateTimeOffset.Parse({Lit(earliest.ToString("O", CultureInfo.InvariantCulture))}, CultureInfo.InvariantCulture)");
            }

            if (date.MaxValue is { } latest)
            {
                rules.Add($"Latest = DateTimeOffset.Parse({Lit(latest.ToString("O", CultureInfo.InvariantCulture))}, CultureInfo.InvariantCulture)");
            }

            if (!date.AllowFuture)
            {
                rules.Add("AllowFuture = false");
            }

            if (!date.AllowPast)
            {
                rules.Add("AllowPast = false");
            }
        }

        var definition = $"new({Lit(field.Name)}, {Lit(field.Quoted)}, Kind.{field.Kind}, Nullable: {Bool(field.Nullable)}, Required: {Bool(field.Required)})";
        return rules.Count == 0 ? definition : definition + " { " + string.Join(", ", rules) + " }";
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Xml(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Writes a C# string literal.</summary>
    private static string Lit(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var c in value)
        {
            text.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }

        return text.Append('"').ToString();
    }

    private const string ProgramFile = """
        using __NS__;

        var builder = WebApplication.CreateBuilder(args);
        var host = Environment.GetEnvironmentVariable("HOST") is { Length: > 0 } h ? h : "127.0.0.1";
        var port = Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } p ? p : "8080";
        builder.WebHost.UseUrls($"http://{host}:{port}");

        // One plain line per message, and only warnings from ASP.NET Core itself.
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var app = builder.Build();
        await Db.InitializeAsync();

        app.MapGet("/health", () => Results.Json(new { status = "ok" }));
        Endpoints.Map(app);
        app.Run();

        """;

    private const string ValuesFile = """
        namespace __NS__;

        using System.Data.Common;
        using System.Globalization;
        using System.Text.Json;
        using System.Text.Json.Nodes;
        using System.Text.RegularExpressions;

        /// <summary>How a value travels in JSON: the contract every Bengine API keeps, whatever its language.</summary>
        public enum Kind
        {
            String,
            Integer,
            Decimal,
            Float,
            Boolean,
            Date,
            Time,
            DateTime,
            DateTimeOffset,
            Uuid,
            Binary,
            Json,
        }

        /// <summary>A column a request reads or writes, and the rules its value follows.</summary>
        public sealed record Field(string Name, string Column, Kind Kind, bool Nullable, bool Required)
        {
            public int? MaxLength { get; init; }

            public int? MinLength { get; init; }

            public string? Pattern { get; init; }

            public bool AllowEmpty { get; init; } = true;

            public decimal? Min { get; init; }

            public decimal? Max { get; init; }

            public bool AllowNegative { get; init; } = true;

            public DateTimeOffset? Earliest { get; init; }

            public DateTimeOffset? Latest { get; init; }

            public bool AllowFuture { get; init; } = true;

            public bool AllowPast { get; init; } = true;
        }

        /// <summary>What is wrong with a request, field by field.</summary>
        public sealed class Errors
        {
            private readonly Dictionary<string, List<string>> _items = [];

            public bool Any => _items.Count > 0;

            public void Add(string field, string message)
            {
                if (!_items.TryGetValue(field, out var list))
                {
                    _items[field] = list = [];
                }

                list.Add(message);
            }

            public IResult Result() => Results.Json(new { error = "The request is not valid.", errors = _items }, statusCode: 400);
        }

        /// <summary>Converts values between JSON, request text, the database, and the answer.</summary>
        public static class Values
        {
            private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

            public static string Describe(Kind kind) => kind switch
            {
                Kind.String => "a string",
                Kind.Integer => "an integer",
                Kind.Decimal or Kind.Float => "a number",
                Kind.Boolean => "true or false",
                Kind.Date => "a date (YYYY-MM-DD)",
                Kind.Time => "a time (HH:MM:SS)",
                Kind.DateTime => "a timestamp (YYYY-MM-DDTHH:MM:SS)",
                Kind.DateTimeOffset => "a timestamp with an offset (YYYY-MM-DDTHH:MM:SS+HH:MM)",
                Kind.Uuid => "a UUID",
                Kind.Binary => "base64",
                _ => "JSON",
            };

            public static bool TryJson(JsonElement element, Kind kind, out object? value)
            {
                value = null;
                if (element.ValueKind == JsonValueKind.Null)
                {
                    return true;
                }

                switch (kind)
                {
                    case Kind.Json:
                        value = element.GetRawText();
                        return true;
                    case Kind.Integer when element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var integer):
                        value = integer;
                        return true;
                    case Kind.Decimal when element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var number):
                        value = number;
                        return true;
                    case Kind.Float when element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var real):
                        value = real;
                        return true;
                    case Kind.Boolean when element.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        value = element.GetBoolean();
                        return true;
                    case Kind.String or Kind.Date or Kind.Time or Kind.DateTime or Kind.DateTimeOffset or Kind.Uuid or Kind.Binary
                        when element.ValueKind == JsonValueKind.String:
                        return TryText(element.GetString()!, kind, out value);
                    default:
                        return false;
                }
            }

            public static bool TryText(string text, Kind kind, out object? value)
            {
                value = null;
                switch (kind)
                {
                    case Kind.String:
                    case Kind.Json:
                        value = text;
                        return true;
                    case Kind.Integer when long.TryParse(text, NumberStyles.Integer, Invariant, out var integer):
                        value = integer;
                        return true;
                    case Kind.Decimal when decimal.TryParse(text, NumberStyles.Number, Invariant, out var number):
                        value = number;
                        return true;
                    case Kind.Float when double.TryParse(text, NumberStyles.Float, Invariant, out var real):
                        value = real;
                        return true;
                    case Kind.Boolean when text is "true" or "false" or "1" or "0":
                        value = text is "true" or "1";
                        return true;
                    case Kind.Date when DateOnly.TryParseExact(text, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date):
                        value = date;
                        return true;
                    case Kind.Time when TimeOnly.TryParse(text, Invariant, DateTimeStyles.None, out var time):
                        value = time;
                        return true;
                    case Kind.DateTime when System.DateTime.TryParse(text, Invariant, DateTimeStyles.RoundtripKind, out var timestamp):
                        value = System.DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified);
                        return true;
                    case Kind.DateTimeOffset when System.DateTimeOffset.TryParse(text, Invariant, DateTimeStyles.AssumeUniversal, out var offset):
                        value = offset;
                        return true;
                    case Kind.Uuid when Guid.TryParse(text, out var uuid):
                        value = uuid;
                        return true;
                    case Kind.Binary:
                        var buffer = new byte[text.Length];
                        if (Convert.TryFromBase64String(text, buffer, out var written))
                        {
                            value = buffer[..written];
                            return true;
                        }

                        return false;
                    default:
                        return false;
                }
            }

            public static void Check(Field field, object value, Errors errors)
            {
                switch (value)
                {
                    case string text when field.Kind == Kind.String:
                        if (!field.AllowEmpty && text.Length == 0)
                        {
                            errors.Add(field.Name, "cannot be empty.");
                        }

                        if (field.MinLength is { } min && text.Length < min)
                        {
                            errors.Add(field.Name, $"is shorter than {min} characters.");
                        }

                        if (field.MaxLength is { } max && text.Length > max)
                        {
                            errors.Add(field.Name, $"is longer than {max} characters.");
                        }

                        if (field.Pattern is { } pattern && !Regex.IsMatch(text, pattern))
                        {
                            errors.Add(field.Name, "does not have the expected format.");
                        }

                        break;

                    case long or decimal or double:
                        var number = Convert.ToDouble(value, Invariant);
                        if (!field.AllowNegative && number < 0)
                        {
                            errors.Add(field.Name, "cannot be negative.");
                        }

                        if (field.Min is { } least && number < (double)least)
                        {
                            errors.Add(field.Name, $"is less than {least}.");
                        }

                        if (field.Max is { } most && number > (double)most)
                        {
                            errors.Add(field.Name, $"is more than {most}.");
                        }

                        break;

                    case DateOnly or System.DateTime or System.DateTimeOffset:
                        var moment = value switch
                        {
                            DateOnly date => new System.DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                            System.DateTime timestamp => new System.DateTimeOffset(System.DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)),
                            _ => (System.DateTimeOffset)value,
                        };

                        if (field.Earliest is { } earliest && moment < earliest)
                        {
                            errors.Add(field.Name, $"is before {earliest:O}.");
                        }

                        if (field.Latest is { } latest && moment > latest)
                        {
                            errors.Add(field.Name, $"is after {latest:O}.");
                        }

                        if (!field.AllowFuture && moment > System.DateTimeOffset.UtcNow)
                        {
                            errors.Add(field.Name, "cannot be in the future.");
                        }

                        if (!field.AllowPast && moment < System.DateTimeOffset.UtcNow.AddMinutes(-1))
                        {
                            errors.Add(field.Name, "cannot be in the past.");
                        }

                        break;
                }
            }

            public static string? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), Invariant);

            public static long? Integer(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), Invariant);

            public static decimal? Decimal(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDecimal(r.GetValue(i), Invariant);

            public static double? Float(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), Invariant);

            public static bool? Boolean(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                bool flag => flag,
                string text => text is "1" or "true" or "t",
                var other => Convert.ToDecimal(other, Invariant) != 0,
            };

            public static DateOnly? Date(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                DateOnly date => date,
                System.DateTime timestamp => DateOnly.FromDateTime(timestamp),
                System.DateTimeOffset offset => DateOnly.FromDateTime(offset.DateTime),
                var other => DateOnly.FromDateTime(System.DateTime.Parse(Convert.ToString(other, Invariant)!, Invariant)),
            };

            public static TimeOnly? Time(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                TimeOnly time => time,
                TimeSpan span => TimeOnly.FromTimeSpan(span),
                System.DateTime timestamp => TimeOnly.FromDateTime(timestamp),
                var other => TimeOnly.Parse(Convert.ToString(other, Invariant)!, Invariant),
            };

            public static System.DateTime? Timestamp(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                System.DateTime timestamp => timestamp,
                System.DateTimeOffset offset => offset.DateTime,
                var other => System.DateTime.Parse(Convert.ToString(other, Invariant)!, Invariant, DateTimeStyles.RoundtripKind),
            };

            public static System.DateTimeOffset? TimestampTz(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                System.DateTimeOffset offset => offset,
                System.DateTime timestamp => timestamp.Kind == DateTimeKind.Unspecified
                    ? new System.DateTimeOffset(System.DateTime.SpecifyKind(timestamp, DateTimeKind.Utc))
                    : new System.DateTimeOffset(timestamp),
                var other => System.DateTimeOffset.Parse(Convert.ToString(other, Invariant)!, Invariant, DateTimeStyles.AssumeUniversal),
            };

            public static Guid? Uuid(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                Guid uuid => uuid,
                byte[] bytes => new Guid(bytes, bigEndian: true),
                var other => Guid.Parse(Convert.ToString(other, Invariant)!),
            };

            public static byte[]? Binary(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i) switch
            {
                byte[] bytes => bytes,
                var other => System.Text.Encoding.UTF8.GetBytes(Convert.ToString(other, Invariant)!),
            };

            public static JsonNode? Json(DbDataReader r, int i) => r.IsDBNull(i) ? null : JsonNode.Parse(Convert.ToString(r.GetValue(i), Invariant)!);
        }

        """;

    private const string HttpFile = """
        namespace __NS__;

        using System.Data.Common;
        using System.Text.Json;

        /// <summary>Reads requests and writes answers the same way for every endpoint.</summary>
        public static class Http
        {
            /// <summary>Runs a handler, answering 409 when the database refuses a change for a constraint and 500 for its other errors.</summary>
            public static async Task<IResult> Guard(Func<Task<IResult>> handler)
            {
                try
                {
                    return await handler();
                }
                catch (DbException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: Db.IsConflict(ex) ? 409 : 500);
                }
            }

            /// <summary>Reads the body, which must be a JSON object.</summary>
            public static async Task<(JsonElement Root, IResult? Error)> BodyAsync(HttpContext http)
            {
                try
                {
                    using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                    return document.RootElement.ValueKind == JsonValueKind.Object
                        ? (document.RootElement.Clone(), null)
                        : (default, Bad("The body is a JSON object."));
                }
                catch (JsonException)
                {
                    return (default, Bad("The body is not JSON."));
                }
            }

            /// <summary>Reads a route parameter as the field's kind.</summary>
            public static object? Route(HttpContext http, string name, Field field, Errors errors) =>
                Text(http.Request.RouteValues[name]?.ToString(), name, field, errors);

            /// <summary>Reads a query parameter as the field's kind.</summary>
            public static object? Query(HttpContext http, string name, Field field, Errors errors) =>
                Text(http.Request.Query.TryGetValue(name, out var values) ? values.ToString() : null, name, field, errors);

            /// <summary>Reads one body field as the field's kind.</summary>
            public static object? Body(JsonElement body, string name, Field field, Errors errors)
            {
                if (!body.TryGetProperty(name, out var element))
                {
                    errors.Add(name, "is required.");
                    return null;
                }

                if (!Values.TryJson(element, field.Kind, out var value))
                {
                    errors.Add(name, $"must be {Values.Describe(field.Kind)}.");
                }

                return value;
            }

            /// <summary>
            /// Reads the body fields a step writes — those the body has — and checks the
            /// validated ones: present when required, and within their rules.
            /// </summary>
            public static List<(Field Field, object? Value)> Read(JsonElement body, Field[] written, Field[] validated, Errors errors)
            {
                var values = new List<(Field Field, object? Value)>();
                foreach (var field in written.Union(validated))
                {
                    var check = validated.Contains(field);
                    var write = written.Contains(field);
                    if (!body.TryGetProperty(field.Name, out var element))
                    {
                        if (check && field.Required)
                        {
                            errors.Add(field.Name, "is required.");
                        }

                        continue;
                    }

                    if (!Values.TryJson(element, field.Kind, out var value))
                    {
                        errors.Add(field.Name, $"must be {Values.Describe(field.Kind)}.");
                        continue;
                    }

                    if (value is null)
                    {
                        if (!field.Nullable)
                        {
                            errors.Add(field.Name, "cannot be null.");
                        }
                        else if (write)
                        {
                            values.Add((field, null));
                        }

                        continue;
                    }

                    if (check)
                    {
                        Values.Check(field, value, errors);
                    }

                    if (write)
                    {
                        values.Add((field, value));
                    }
                }

                return values;
            }

            /// <summary>Reads a whole-number query parameter from 1 to a limit.</summary>
            public static int Number(HttpContext http, string name, int fallback, int max, Errors errors)
            {
                if (!http.Request.Query.TryGetValue(name, out var values))
                {
                    return fallback;
                }

                if (int.TryParse(values.ToString(), out var number) && number >= 1 && number <= max)
                {
                    return number;
                }

                errors.Add(name, $"must be a whole number from 1 to {max}.");
                return fallback;
            }

            /// <summary>Reads ?sort=column (or -column) into an ORDER BY list that ends with the default order, so pages are stable.</summary>
            public static string Order(HttpContext http, Field[] sorts, string fallback, Errors errors)
            {
                if (!http.Request.Query.TryGetValue("sort", out var values) || values.ToString().Length == 0)
                {
                    return fallback;
                }

                var text = values.ToString();
                var name = text.TrimStart('-');
                var field = sorts.FirstOrDefault(f => f.Name == name);
                if (field is null)
                {
                    errors.Add("sort", sorts.Length == 0 ? "is not available." : $"can be one of: {string.Join(", ", sorts.Select(f => f.Name))}.");
                    return fallback;
                }

                var rest = fallback.Split(", ").Where(c => c != field.Column);
                return string.Join(", ", new[] { $"{field.Column} {(text.StartsWith('-') ? "DESC" : "ASC")}" }.Concat(rest));
            }

            public static IResult NotFound() => Results.Json(new { error = "Not found." }, statusCode: 404);

            public static IResult Bad(string message) => Results.Json(new { error = message }, statusCode: 400);

            public static IResult Answer(object? value, int status) =>
                status == 204 || value is null ? Results.StatusCode(status) : Results.Json(value, statusCode: status);

            /// <summary>The values written, as the answer when the row cannot be read back; a JSON column answers its JSON, not its text.</summary>
            public static Dictionary<string, object?> Echo(List<(Field Field, object? Value)> values) =>
                values.ToDictionary(
                    v => v.Field.Name,
                    v => v.Field.Kind == Kind.Json && v.Value is string json ? System.Text.Json.Nodes.JsonNode.Parse(json) : v.Value);

            private static object? Text(string? text, string name, Field field, Errors errors)
            {
                if (text is null)
                {
                    errors.Add(name, "is required.");
                    return null;
                }

                if (!Values.TryText(text, field.Kind, out var value))
                {
                    errors.Add(name, $"must be {Values.Describe(field.Kind)}.");
                }

                return value;
            }
        }

        """;
}
