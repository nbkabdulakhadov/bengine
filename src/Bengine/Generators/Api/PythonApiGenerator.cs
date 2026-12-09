namespace Bengine.Generators.Api;

using System.Globalization;
using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Flows;
using Bengine.Models.Flows;
using Bengine.Validation;

/// <summary>
/// Generates a Python API on FastAPI, served by uvicorn, that runs a schema's flows
/// through the plain DB-API driver of the database it talks to. Its endpoints are
/// ordinary functions, which FastAPI runs in its thread pool.
/// </summary>
public sealed class PythonApiGenerator : ApiGeneratorBase
{
    private const int LineLength = 100;

    // Python's keywords, which no generated name may be.
    private static readonly string[] Keywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
        "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
        "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
    ];

    // Names the generated modules import or define, which a table's class, a column's
    // attribute, or a flow's function must not take.
    private static readonly string[] Taken =
    [
        "Annotated", "Any", "APIRouter", "Body", "Decimal", "Depends", "Field", "Kind", "Request", "Response",
        "FIELDS", "db", "dt", "web", "router", "dict", "len", "list", "str", "int", "next", "print", "type", "object",
    ];

    /// <inheritdoc />
    public override Language Language => Language.Python;

    /// <inheritdoc />
    public override ApiFramework Framework => ApiFramework.FastApi;

    /// <inheritdoc />
    public override string Tool => "python3";

    /// <inheritdoc />
    public override IReadOnlyList<DatabaseProvider> Providers { get; } =
        [DatabaseProvider.PostgreSql, DatabaseProvider.SqlServer, DatabaseProvider.MySql, DatabaseProvider.Sqlite, DatabaseProvider.Oracle];

    // The virtual environment's interpreter, which Windows keeps under Scripts.
    private static string Interpreter => OperatingSystem.IsWindows() ? ".venv/Scripts/python.exe" : ".venv/bin/python";

    /// <inheritdoc />
    protected override PlaceholderStyle PlaceholdersFor(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.Sqlite => PlaceholderStyle.Question,
        DatabaseProvider.Oracle => PlaceholderStyle.ColonNamed,
        _ => PlaceholderStyle.Percent,
    };

    /// <inheritdoc />
    protected override IReadOnlyList<ProjectCommand> Setup(ApiPlan plan, string name) =>
    [
        new ProjectCommand { Program = "python3", Arguments = ["-m", "venv", ".venv"] },
        new ProjectCommand { Program = Interpreter, Arguments = ["-m", "pip", "install", "-r", "requirements.txt"] },
    ];

    /// <inheritdoc />
    protected override ProjectCommand Start(ApiPlan plan, string name) =>
        new() { Program = Interpreter, Arguments = ["-m", "uvicorn", "main:app", "--host", "{host}", "--port", "{port}"] };

    /// <inheritdoc />
    protected override IEnumerable<ProjectFile> Render(ApiPlan plan, string name)
    {
        var names = new Names(plan);
        yield return File("requirements.txt", Requirements(plan.Provider));
        yield return File("main.py", MainFile.Replace("__TITLE__", Lit(plan.Name + " API")));
        yield return File("values.py", ValuesFile);
        yield return File("web.py", WebFile);
        yield return File("db.py", Db(plan));
        yield return File("models.py", Models(plan, names));
        yield return File("endpoints.py", Endpoints(plan, names));
    }

    private static ProjectFile File(string path, string content) => new() { Path = path, Content = content };

    private static string Requirements(DatabaseProvider provider)
    {
        var driver = provider switch
        {
            DatabaseProvider.PostgreSql => "psycopg[binary]==3.3.9\n",
            DatabaseProvider.SqlServer => "pymssql==2.4.7\n",
            DatabaseProvider.MySql => "PyMySQL==1.2.4\n",
            DatabaseProvider.Oracle => "oracledb==26.2.0\n",
            _ => string.Empty,
        };

        return "fastapi==0.165.2\nuvicorn==0.55.0\n" + driver;
    }

    private static string Db(ApiPlan plan)
    {
        var p = plan.Provider;
        var (imports, driver, connection, open) = p switch
        {
            DatabaseProvider.PostgreSql => (
                "import os\n",
                "import psycopg\nfrom psycopg.types.string import TextLoader\n",
                "psycopg.Connection",
                """"
                def open_connection() -> Connection:
                    """Opens a connection from the DB_* environment variables."""
                    connection = psycopg.connect(
                        host=env("DB_HOST", "localhost"),
                        port=int(env("DB_PORT", "5432")),
                        dbname=env("DB_NAME", "postgres"),
                        user=env("DB_USER", "postgres"),
                        password=env("DB_PASSWORD", ""),
                    )
                    # JSON columns are read as their text, as every other database gives them.
                    connection.adapters.register_loader("json", TextLoader)
                    connection.adapters.register_loader("jsonb", TextLoader)
                    return connection
                """"),
            DatabaseProvider.SqlServer => (
                "import os\n",
                "import pymssql\n",
                "pymssql.Connection",
                """"
                def open_connection() -> Connection:
                    """Opens a connection from the DB_* environment variables."""
                    return pymssql.connect(
                        server=env("DB_HOST", "localhost"),
                        port=env("DB_PORT", "1433"),
                        database=env("DB_NAME", "master"),
                        user=env("DB_USER", "sa"),
                        password=env("DB_PASSWORD", ""),
                        use_datetime2=True,
                    )
                """"),
            DatabaseProvider.MySql => (
                "import datetime as dt\nimport os\nimport uuid\n",
                "import pymysql\nfrom pymysql.constants import CLIENT\n",
                "pymysql.connections.Connection",
                """"
                def open_connection() -> Connection:
                    """Opens a connection from the DB_* environment variables, in UTC."""
                    return pymysql.connect(
                        host=env("DB_HOST", "localhost"),
                        port=int(env("DB_PORT", "3306")),
                        database=env("DB_NAME", "") or None,
                        user=env("DB_USER", "root"),
                        password=env("DB_PASSWORD", ""),
                        charset="utf8mb4",
                        init_command="SET time_zone = '+00:00'",
                        # An update counts the rows it matched, not only those it changed.
                        client_flag=CLIENT.FOUND_ROWS,
                    )
                """"),
            DatabaseProvider.Oracle => (
                "import datetime as dt\nimport os\nimport uuid\n",
                "import oracledb\n",
                "oracledb.Connection",
                """"
                # CLOBs and BLOBs come as str and bytes, and NUMBER as an exact Decimal.
                oracledb.defaults.fetch_lobs = False
                oracledb.defaults.fetch_decimals = True


                def open_connection() -> Connection:
                    """Opens a connection from the DB_* environment variables, in UTC."""
                    connection = oracledb.connect(
                        user=env("DB_USER", "system"),
                        password=env("DB_PASSWORD", ""),
                        dsn=f"{env('DB_HOST', 'localhost')}:{env('DB_PORT', '1521')}/{env('DB_NAME', 'FREEPDB1')}",
                    )
                    cursor = connection.cursor()
                    try:
                        cursor.execute("ALTER SESSION SET TIME_ZONE = 'UTC'")
                    finally:
                        cursor.close()
                    return connection
                """"),
            _ => (
                "import datetime as dt\nimport os\nimport sqlite3\nimport uuid\n",
                string.Empty,
                "sqlite3.Connection",
                """"
                def open_connection() -> Connection:
                    """Opens the database file DB_PATH, with its foreign keys enforced."""
                    connection = sqlite3.connect(env("DB_PATH", "app.db"))
                    connection.execute("PRAGMA foreign_keys = ON")
                    return connection
                """"),
        };

        var module = p switch
        {
            DatabaseProvider.PostgreSql => "psycopg",
            DatabaseProvider.SqlServer => "pymssql",
            DatabaseProvider.MySql => "pymysql",
            DatabaseProvider.Oracle => "oracledb",
            _ => "sqlite3",
        };

        var adapt = p switch
        {
            DatabaseProvider.SqlServer => """"
                def adapt(value: Any) -> Any:
                    """Converts a value to what the driver writes: bytes as a binary literal, not a string."""
                    return bytearray(value) if isinstance(value, bytes) else value
                """",
            DatabaseProvider.MySql => """"
                def adapt(value: Any) -> Any:
                    """Converts a value to what the driver writes: timestamps with an offset in UTC, UUIDs as text."""
                    if isinstance(value, dt.datetime) and value.tzinfo is not None:
                        return value.astimezone(dt.UTC).replace(tzinfo=None)
                    if isinstance(value, uuid.UUID):
                        return str(value)
                    return value
                """",
            DatabaseProvider.Oracle => """"
                def adapt(value: Any) -> Any:
                    """Converts a value to what Oracle stores: booleans as 0 or 1, UUIDs as RAW(16), times as intervals."""
                    match value:
                        case bool():
                            return int(value)
                        case uuid.UUID():
                            return value.bytes
                        case dt.time():
                            return dt.timedelta(
                                hours=value.hour, minutes=value.minute, seconds=value.second, microseconds=value.microsecond
                            )
                        case dt.datetime() if value.tzinfo is not None:
                            return value.astimezone(dt.UTC).replace(tzinfo=None)
                    return value
                """",
            DatabaseProvider.Sqlite => """"
                def adapt(value: Any) -> Any:
                    """Converts a value to what SQLite stores: dates, times, decimals, and UUIDs as text."""
                    match value:
                        case dt.datetime():
                            return value.isoformat(" ")
                        case dt.date() | dt.time():
                            return value.isoformat()
                        case Decimal() | uuid.UUID():
                            return str(value)
                    return value
                """",
            _ => """"
                def adapt(value: Any) -> Any:
                    """Converts a value to what the driver writes: psycopg takes every kind as it is."""
                    return value
                """",
        };

        var bind = p == DatabaseProvider.Oracle
            ? """"
                def bind(parameters: Parameters) -> dict[str, Any]:
                    """Gives the parameters as the driver takes them: p0, p1, … by name."""
                    return {f"p{index}": adapt(value) for index, (_, value) in enumerate(parameters)}
                """"
            : """"
                def bind(parameters: Parameters) -> tuple[Any, ...]:
                    """Gives the parameters as the driver takes them, in placeholder order."""
                    return tuple(adapt(value) for _, value in parameters)
                """";

        var placeholder = p switch
        {
            DatabaseProvider.Sqlite => "\"?\"",
            DatabaseProvider.Oracle => "f\":p{index}\"",
            _ => "\"%s\"",
        };

        var page = plan.Paging == ApiPaging.OffsetFetch
            ? "f\" OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY\""
            : "f\" LIMIT {limit} OFFSET {offset}\"";

        var conflict = p == DatabaseProvider.MySql
            ? """"
                def is_conflict(error: Exception) -> bool:
                    """Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL)."""
                    # 1364: a NOT NULL column without a default got no value, which PyMySQL counts as a DataError.
                    return isinstance(error, pymysql.IntegrityError) or (
                        isinstance(error, pymysql.DataError) and bool(error.args) and error.args[0] == 1364
                    )
                """"
            : $$""""
                def is_conflict(error: Exception) -> bool:
                    """Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL)."""
                    return isinstance(error, {{module}}.IntegrityError)
                """";

        var insertKey = p == DatabaseProvider.Oracle
            ? """"


                def insert_key(connection: Connection, sql: str, parameters: Parameters) -> Any:
                    """Runs an insert that returns its key INTO :key, and gives the key."""
                    cursor = connection.cursor()
                    try:
                        key = cursor.var(int)
                        cursor.execute(sql, {**bind(parameters), "key": key})
                        return key.getvalue()[0]
                    finally:
                        cursor.close()
                """"
            : string.Empty;

        var decimalImport = p == DatabaseProvider.Sqlite ? "from decimal import Decimal\n" : string.Empty;
        var schema = string.Concat(plan.SchemaStatements.Select(s => $"    {Lit(s)},\n"));
        return $$""""
            """Opens connections to the database and runs statements on it."""

            {{imports}}from collections.abc import Iterator, Sequence
            from contextlib import contextmanager
            {{decimalImport}}from typing import Any

            {{(driver.Length > 0 ? driver + "\n" : string.Empty)}}from values import Field, to_json

            # The statements that create the schema's tables, indexes, sequences, and views, in order.
            SCHEMA: tuple[str, ...] = (
            {{schema}})

            # A query that fails while the schema has not been created.
            PROBE = {{Lit(plan.SchemaProbe)}}

            # What the driver raises when the database refuses a statement.
            Error = {{module}}.Error

            Connection = {{connection}}

            # Values a statement binds, each with the column whose type it has, in placeholder order.
            Parameters = Sequence[tuple[Field, Any]]


            def env(name: str, fallback: str) -> str:
                """Reads an environment variable; an empty one counts as missing."""
                return os.environ.get(name) or fallback


            {{open.TrimEnd()}}


            @contextmanager
            def connect() -> Iterator[Connection]:
                """Opens a connection for one request: it commits when the block succeeds and rolls back when it fails."""
                connection = open_connection()
                try:
                    yield connection
                    connection.commit()
                except BaseException:
                    connection.rollback()
                    raise
                finally:
                    connection.close()


            def placeholder(index: int) -> str:
                """Gets the placeholder of the parameter at an index, from 0."""
                return {{placeholder}}


            def page(limit: int, offset: int) -> str:
                """Limits a query to a page."""
                return {{page}}


            {{bind.TrimEnd()}}


            {{adapt.TrimEnd()}}


            {{conflict.TrimEnd()}}


            def execute(connection: Connection, sql: str, parameters: Parameters = ()) -> Any:
                """Runs a statement and gives its cursor."""
                cursor = connection.cursor()
                if parameters:
                    cursor.execute(sql, bind(parameters))
                else:
                    cursor.execute(sql)
                return cursor


            def query(connection: Connection, sql: str, parameters: Parameters, fields: Sequence[Field]) -> list[dict[str, Any]]:
                """Runs a query and reads its rows as JSON objects, column by column in select-list order."""
                cursor = execute(connection, sql, parameters)
                try:
                    rows = cursor.fetchall()
                finally:
                    cursor.close()
                return [row_of(fields, row) for row in rows]


            def query_one(connection: Connection, sql: str, parameters: Parameters, fields: Sequence[Field]) -> dict[str, Any] | None:
                """Runs a query and reads its first row as a JSON object, or gives None when it has none."""
                cursor = execute(connection, sql, parameters)
                try:
                    row = cursor.fetchone()
                finally:
                    cursor.close()
                return None if row is None else row_of(fields, row)


            def run(connection: Connection, sql: str, parameters: Parameters = ()) -> int:
                """Runs a statement and gives how many rows it changed."""
                cursor = execute(connection, sql, parameters)
                try:
                    return cursor.rowcount
                finally:
                    cursor.close(){{insertKey.TrimEnd()}}


            def row_of(fields: Sequence[Field], row: Sequence[Any]) -> dict[str, Any]:
                """Reads a row by position, each value as its column's kind travels in JSON."""
                return {field.name: to_json(value, field.kind) for field, value in zip(fields, row)}


            def assignments(values: Parameters) -> str:
                """Writes an update's SET list: each column the body has, with its placeholder."""
                return ", ".join(f"{field.column} = {placeholder(index)}" for index, (field, _) in enumerate(values))


            def insert_values(values: Parameters, output: str, empty: str) -> str:
                """Writes what follows INSERT INTO table: the columns the body has and their placeholders."""
                if not values:
                    return output + empty
                columns = ", ".join(field.column for field, _ in values)
                return f" ({columns}){output} VALUES ({', '.join(placeholder(index) for index in range(len(values)))})"


            def initialize() -> None:
                """Creates the schema when its first table is missing, unless DB_INIT is 0."""
                if env("DB_INIT", "1") == "0":
                    return
                connection = open_connection()
                try:
                    try:
                        run(connection, PROBE)
                        return
                    except Error:
                        connection.rollback()
                    for statement in SCHEMA:
                        run(connection, statement)
                    connection.commit()
                finally:
                    connection.close()

            """";
    }

    private static string Models(ApiPlan plan, Names names)
    {
        var fields = plan.Entities.SelectMany(e => e.Fields).ToList();
        var text = new StringBuilder();
        text.AppendLine("\"\"\"The tables the endpoints use: each column as requests read and write it, in select-list order.\"\"\"").AppendLine();
        var imports = new List<string>();
        if (fields.Any(f => f.Validation.Date is { MinValue: not null } or { MaxValue: not null }))
        {
            imports.Add("import datetime as dt");
        }

        if (fields.Any(f => f.Validation.Numeric is { MinValue: not null } or { MaxValue: not null }))
        {
            imports.Add("from decimal import Decimal");
        }

        if (imports.Count > 0)
        {
            text.AppendLine(string.Join("\n", imports)).AppendLine();
        }

        text.AppendLine("from values import Field, Kind");
        foreach (var entity in plan.Entities)
        {
            text.AppendLine().AppendLine();
            text.AppendLine($"class {names.Class(entity)}:");
            text.AppendLine($"    \"\"\"The columns of {Doc(entity.Table.Name)}.\"\"\"").AppendLine();
            foreach (var field in entity.Fields)
            {
                text.AppendLine(Call("    ", $"{names.Member(entity, field)} = Field", FieldArguments(field)));
            }

            var members = entity.Fields.Select(f => names.Member(entity, f)).ToList();
            text.AppendLine(Call("    ", "FIELDS = ", members.Count == 1 ? [members[0] + ","] : members, trailingComma: members.Count > 1));
        }

        return text.ToString();
    }

    private static List<string> FieldArguments(ApiField field)
    {
        var arguments = new List<string>
        {
            Lit(field.Name),
            Lit(field.Quoted),
            "Kind." + KindName(field.Kind),
            $"nullable={Bool(field.Nullable)}",
            $"required={Bool(field.Required)}",
        };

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
            arguments.Add($"max_length={max}");
        }

        if (validation.String is { } text)
        {
            if (text.MinLength is { } min)
            {
                arguments.Add($"min_length={min}");
            }

            if (text.Pattern is { } pattern)
            {
                arguments.Add($"pattern={Lit(pattern)}");
            }

            if (!text.AllowEmpty)
            {
                arguments.Add("allow_empty=False");
            }
        }

        if (validation.Numeric is { } numeric)
        {
            if (numeric.MinValue is { } min)
            {
                arguments.Add($"min=Decimal(\"{min.ToString(CultureInfo.InvariantCulture)}\")");
            }

            if (numeric.MaxValue is { } most)
            {
                arguments.Add($"max=Decimal(\"{most.ToString(CultureInfo.InvariantCulture)}\")");
            }

            if (!numeric.AllowNegative)
            {
                arguments.Add("allow_negative=False");
            }
        }

        if (validation.Date is { } date)
        {
            if (date.MinValue is { } earliest)
            {
                arguments.Add($"earliest=dt.datetime.fromisoformat({Lit(Moment(earliest))})");
            }

            if (date.MaxValue is { } latest)
            {
                arguments.Add($"latest=dt.datetime.fromisoformat({Lit(Moment(latest))})");
            }

            if (!date.AllowFuture)
            {
                arguments.Add("allow_future=False");
            }

            if (!date.AllowPast)
            {
                arguments.Add("allow_past=False");
            }
        }

        return arguments;
    }

    private static string Endpoints(ApiPlan plan, Names names)
    {
        var text = new StringBuilder();
        text.AppendLine("\"\"\"The schema's flows, one endpoint each.\"\"\"").AppendLine();
        text.AppendLine("from typing import Annotated, Any").AppendLine();
        text.AppendLine("from fastapi import APIRouter, Depends, Request, Response").AppendLine();
        text.AppendLine("import db");
        text.AppendLine("import web");
        text.AppendLine(Call(string.Empty, "from models import ", [.. plan.Entities.Select(names.Class).Order(StringComparer.Ordinal)], parentheses: false));
        text.AppendLine();
        text.AppendLine("# The request's JSON body, read before an endpoint runs: anything but an object answers 400.");
        text.AppendLine("Body = Annotated[dict[str, Any], Depends(web.json_body)]");
        foreach (var endpoint in plan.Endpoints)
        {
            text.AppendLine().AppendLine();
            Handler(text, endpoint, names);
        }

        text.AppendLine().AppendLine();
        text.AppendLine("router = APIRouter()");
        text.AppendLine();
        text.AppendLine("# Literal segments before parameters, so a route such as /users/me is not taken for /users/{id}.");
        foreach (var endpoint in plan.Endpoints.OrderBy(e => e.Route, Comparer<string>.Create(CompareRoutes)))
        {
            text.AppendLine($"router.add_api_route({Lit(endpoint.Route)}, {names.Handler(endpoint)}, methods=[\"{endpoint.Method.ToString().ToUpperInvariant()}\"])");
        }

        return text.ToString();
    }

    private static void Handler(StringBuilder text, ApiEndpoint endpoint, Names names)
    {
        var entity = endpoint.Entity;
        var fields = names.Class(entity) + ".FIELDS";
        string FieldRef(ApiField field) => $"{names.Class(entity)}.{names.Member(entity, field)}";
        string FieldList(IEnumerable<ApiField> list) => "[" + string.Join(", ", list.Select(FieldRef)) + "]";
        void Line(string line = "") => text.AppendLine(line);
        void Errors()
        {
            Line("    if errors:");
            Line("        return errors.answer()");
            Line();
        }

        var reads = endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Body);
        Line($"def {names.Handler(endpoint)}(request: Request{(reads ? ", body: Body" : string.Empty)}) -> Response:");
        Line($"    \"\"\"{Doc(endpoint.Flow.Name)}: {endpoint.Method.ToString().ToUpperInvariant()} {Doc(endpoint.Route)}.\"\"\"");
        Line("    errors = web.Errors()");

        var inputs = new Dictionary<FlowValue, string>();
        var variables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in endpoint.Inputs)
        {
            var source = input.Value.Source.ToString().ToLowerInvariant();
            var variable = Unique($"{source}_{Identifier(input.Value.Name, "value")}", variables);
            inputs[input.Value] = variable;
            var reader = input.Value.Source switch
            {
                FlowValueSource.Route => "web.route(request",
                FlowValueSource.Query => "web.query(request",
                _ => "web.body_value(body",
            };
            Line($"    {variable} = {reader}, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errors)");
        }

        string Parameters(ApiStatement statement, string? key = null) =>
            "[" + string.Join(", ", statement.Parameters.Select(p => $"({FieldRef(p.Field)}, {(p.Value is null ? key : inputs.GetValueOrDefault(p.Value, "None"))})")) + "]";

        var status = endpoint.Status;
        switch (endpoint.Kind)
        {
            case FlowStepKind.List:
                var list = endpoint.List!;
                Line($"    page = web.number(request, \"page\", 1, {int.MaxValue}, errors)");
                Line($"    size = web.number(request, \"pageSize\", {list.PageSize}, {FlowValidator.MaxPageSize}, errors)");
                Line(Call("    ", "where, parameters = web.filters", ["request", FieldList(list.Filters), "errors"]));
                Line(Call("    ", "order = web.order", ["request", FieldList(list.Sorts), Lit(list.DefaultOrder), "errors"]));
                Errors();
                Line(Sum("    ", "sql", [Lit(list.Select), "where", "\" ORDER BY \"", "order", "db.page(size + 1, (page - 1) * size)"]));
                Line("    with db.connect() as connection:");
                Line($"        rows = db.query(connection, sql, parameters, {fields})");
                Line($"    return web.answer({{\"items\": rows[:size], \"page\": page, \"pageSize\": size, \"hasMore\": len(rows) > size}}, {status})");
                break;

            case FlowStepKind.Find:
                Errors();
                Line("    with db.connect() as connection:");
                Line(Call("        ", "row = db.query_one", ["connection", Lit(endpoint.Find!.Sql), Parameters(endpoint.Find), fields]));
                Line($"    return web.answer(row, {status}) if row is not None else web.not_found()");
                break;

            case FlowStepKind.Delete:
                Errors();
                Line("    with db.connect() as connection:");
                Line(Call("        ", "deleted = db.run", ["connection", Lit(endpoint.Delete!.Sql), Parameters(endpoint.Delete)]));
                Line($"    return web.answer(None, {status}) if deleted > 0 else web.not_found()");
                break;

            case FlowStepKind.Update:
                Line(Call("    ", "written = web.read", ["body", FieldList(endpoint.Body), FieldList(endpoint.Validate), "errors"]));
                Errors();
                Line("    if not written:");
                Line(Call("        ", "return web.bad", [Lit("The body has none of the fields this update writes: " + string.Join(", ", endpoint.Body.Select(f => f.Name)) + ".")]));
                Line();
                var set = new List<string> { Lit(endpoint.UpdatePrefix!), "db.assignments(written)" };
                var matched = new List<string> { "*written" };
                for (var i = 0; i < endpoint.Match.Count; i++)
                {
                    var condition = endpoint.Match[i];
                    set.Add(Lit((i == 0 ? " WHERE " : " AND ") + condition.Field.Quoted + " = "));
                    set.Add(i == 0 ? "db.placeholder(len(written))" : $"db.placeholder(len(written) + {i})");
                    matched.Add($"({FieldRef(condition.Field)}, {inputs[condition.Value]})");
                }

                Line(Sum("    ", "sql", set));
                Line("    with db.connect() as connection:");
                Line($"        if db.run(connection, sql, [{string.Join(", ", matched)}]) == 0:");
                Line("            return web.not_found()");
                Line(Call("        ", "row = db.query_one", ["connection", Lit(endpoint.Find!.Sql), Parameters(endpoint.Find), fields]));
                Line($"    return web.answer(row, {status}) if row is not None else web.not_found()");
                break;

            case FlowStepKind.Insert:
                var insert = endpoint.Insert!;
                Line(Call("    ", "written = web.read", ["body", FieldList(endpoint.Body), FieldList(endpoint.Validate), "errors"]));
                Errors();
                var parts = new List<string> { Lit(insert.Into), $"db.insert_values(written, {Lit(insert.Output)}, {Lit(insert.Empty)})" };
                if (insert.Returning.Length > 0)
                {
                    parts.Add(Lit(insert.Returning));
                }

                Line(Sum("    ", "sql", parts));
                Line("    with db.connect() as connection:");
                switch (insert.Mode)
                {
                    case ApiInsertMode.Returning:
                        Line($"        row = db.query_one(connection, sql, written, {fields})");
                        Line($"    return web.answer(row, {status})");
                        break;

                    case ApiInsertMode.Echo:
                        Line("        db.run(connection, sql, written)");
                        Line($"    return web.answer(web.echo(written), {status})");
                        break;

                    default:
                        var readBack = insert.ReadBack!;
                        string parameters;
                        if (insert.Mode == ApiInsertMode.ReturningInto)
                        {
                            Line("        key = db.insert_key(connection, sql, written)");
                            parameters = Parameters(readBack, "key");
                        }
                        else
                        {
                            Line("        db.run(connection, sql, written)");
                            parameters = insert.Mode == ApiInsertMode.ByKey
                                ? "[" + string.Join(", ", readBack.Parameters.Select(p => $"({FieldRef(p.Field)}, web.value_of(written, {FieldRef(p.Field)}))")) + "]"
                                : Parameters(readBack);
                        }

                        Line(Call("        ", "row = db.query_one", ["connection", Lit(readBack.Sql), parameters, fields]));
                        Line($"    return web.answer(row if row is not None else web.echo(written), {status})");
                        break;
                }

                break;
        }
    }

    // Orders routes so that, segment by segment, a literal comes before a parameter.
    private static int CompareRoutes(string? left, string? right)
    {
        var a = FlowRoute.Segments(left ?? string.Empty);
        var b = FlowRoute.Segments(right ?? string.Empty);
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var order = (FlowRoute.ParameterName(a[i]) is null ? 0 : 1).CompareTo(FlowRoute.ParameterName(b[i]) is null ? 0 : 1);
            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }

    // Writes a call on one line when it fits, otherwise one argument per line.
    private static string Call(string indent, string head, IReadOnlyList<string> arguments, bool trailingComma = true, bool parentheses = true)
    {
        var line = $"{indent}{head}{(parentheses ? "(" : string.Empty)}{string.Join(", ", arguments)}{(parentheses ? ")" : string.Empty)}";
        if (line.Length <= LineLength)
        {
            return line;
        }

        var text = new StringBuilder().Append(indent).Append(head).Append("(\n");
        for (var i = 0; i < arguments.Count; i++)
        {
            text.Append(indent).Append("    ").Append(arguments[i]).Append(i < arguments.Count - 1 || (trailingComma && arguments.Count > 1) ? ",\n" : "\n");
        }

        return text.Append(indent).Append(')').ToString();
    }

    // Writes target = a + b + …, on one line when it fits, otherwise one term per line.
    private static string Sum(string indent, string target, IReadOnlyList<string> terms)
    {
        var line = $"{indent}{target} = {string.Join(" + ", terms)}";
        if (line.Length <= LineLength)
        {
            return line;
        }

        var text = new StringBuilder().Append(indent).Append(target).Append(" = (\n");
        for (var i = 0; i < terms.Count; i++)
        {
            text.Append(indent).Append("    ").Append(i == 0 ? string.Empty : "+ ").Append(terms[i]).Append('\n');
        }

        return text.Append(indent).Append(')').ToString();
    }

    private static string KindName(ApiValueKind kind) => kind switch
    {
        ApiValueKind.DateTime => "DATETIME",
        ApiValueKind.DateTimeOffset => "DATETIME_OFFSET",
        _ => kind.ToString().ToUpperInvariant(),
    };

    private static string Moment(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "True" : "False";

    // A name for Python: lower-case words joined by '_', never a keyword or a name the modules use.
    private static string Identifier(string name, string prefix)
    {
        var words = new string([.. name.ToSnakeCase().Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_')]).Trim('_');
        if (words.Length == 0 || char.IsAsciiDigit(words[0]))
        {
            words = prefix + (words.Length == 0 ? string.Empty : "_" + words);
        }

        return Keywords.Contains(words) || Taken.Contains(words) ? words + "_" : words;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var i = 2; !taken.Add(candidate); i++)
        {
            candidate = name + i.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    // Escapes text for a docstring.
    private static string Doc(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>Writes a Python string literal, in double quotes unless the text has some and no single ones.</summary>
    private static string Lit(string value)
    {
        var quote = value.Contains('"') && !value.Contains('\'') ? '\'' : '"';
        var text = new StringBuilder().Append(quote);
        foreach (var c in value)
        {
            text.Append(c switch
            {
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when c == quote => "\\" + c,
                _ when char.IsControl(c) => $"\\x{(int)c:x2}",
                _ => c.ToString(),
            });
        }

        return text.Append(quote).ToString();
    }

    // The Python names of a plan's tables, columns, and flows.
    private sealed class Names
    {
        private readonly Dictionary<ApiEntity, string> _classes = [];
        private readonly Dictionary<ApiEntity, string[]> _members = [];
        private readonly Dictionary<ApiEndpoint, string> _handlers = [];

        public Names(ApiPlan plan)
        {
            var classes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entity in plan.Entities)
            {
                var name = Keywords.Contains(entity.TypeName) || Taken.Contains(entity.TypeName) ? entity.TypeName + "Table" : entity.TypeName;
                _classes[entity] = Unique(name, classes);
                var members = new HashSet<string>(StringComparer.Ordinal);
                _members[entity] = [.. entity.Fields.Select(f => Unique(Identifier(f.Name, "column"), members))];
            }

            var functions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var endpoint in plan.Endpoints)
            {
                _handlers[endpoint] = Unique(Identifier(endpoint.Handler, "flow"), functions);
            }
        }

        public string Class(ApiEntity entity) => _classes[entity];

        public string Member(ApiEntity entity, ApiField field) => _members[entity][field.Ordinal];

        public string Handler(ApiEndpoint endpoint) => _handlers[endpoint];
    }

    private const string MainFile = """"
        """The API's entry point, which uvicorn serves: python -m uvicorn main:app."""

        import os
        from collections.abc import AsyncIterator
        from contextlib import asynccontextmanager

        import uvicorn
        from fastapi import FastAPI, Request, Response
        from starlette.exceptions import HTTPException

        import db
        import web
        from endpoints import router


        @asynccontextmanager
        async def lifespan(_: FastAPI) -> AsyncIterator[None]:
            """Creates the schema before the first request, unless DB_INIT is 0."""
            db.initialize()
            yield


        app = FastAPI(title=__TITLE__, lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)


        @app.exception_handler(db.Error)
        async def database_error(_: Request, error: Exception) -> Response:
            """A change the database refuses for a constraint answers 409; its other errors 500."""
            return web.error(str(error), 409 if db.is_conflict(error) else 500)


        @app.exception_handler(HTTPException)
        async def http_error(_: Request, error: HTTPException) -> Response:
            """FastAPI's own errors (no such route, a method the route does not take) answer like the endpoints'."""
            return web.error(str(error.detail), error.status_code, error.headers)


        @app.exception_handler(Exception)
        async def server_error(_: Request, error: Exception) -> Response:
            """Anything else answers 500 in the same shape; uvicorn logs it."""
            return web.error("The server could not answer.", 500)


        @app.get("/health")
        async def health() -> dict[str, str]:
            """Answers while the API runs."""
            return {"status": "ok"}


        app.include_router(router)

        if __name__ == "__main__":
            uvicorn.run(app, host=os.environ.get("HOST") or "127.0.0.1", port=int(os.environ.get("PORT") or "8080"))

        """";

    private const string ValuesFile = """"
        """How values travel between JSON, request text, and the database: the contract every Bengine API keeps, whatever its language."""

        import base64
        import datetime as dt
        import json
        import math
        import re
        import uuid
        from dataclasses import dataclass
        from decimal import Decimal
        from enum import Enum, auto
        from typing import Any

        INTEGER = re.compile(r"[+-]?[0-9]+")
        DECIMAL = re.compile(r"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)")
        FLOAT = re.compile(r"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?")
        DATE = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}")
        INT64 = range(-(2**63), 2**63)


        class Kind(Enum):
            """How a column's value travels in JSON."""

            STRING = auto()
            INTEGER = auto()
            DECIMAL = auto()
            FLOAT = auto()
            BOOLEAN = auto()
            DATE = auto()
            TIME = auto()
            DATETIME = auto()
            DATETIME_OFFSET = auto()
            UUID = auto()
            BINARY = auto()
            JSON = auto()


        DESCRIPTIONS = {
            Kind.STRING: "a string",
            Kind.INTEGER: "an integer",
            Kind.DECIMAL: "a number",
            Kind.FLOAT: "a number",
            Kind.BOOLEAN: "true or false",
            Kind.DATE: "a date (YYYY-MM-DD)",
            Kind.TIME: "a time (HH:MM:SS)",
            Kind.DATETIME: "a timestamp (YYYY-MM-DDTHH:MM:SS)",
            Kind.DATETIME_OFFSET: "a timestamp with an offset (YYYY-MM-DDTHH:MM:SS+HH:MM)",
            Kind.UUID: "a UUID",
            Kind.BINARY: "base64",
            Kind.JSON: "JSON",
        }

        NUMBERS = (Kind.INTEGER, Kind.DECIMAL, Kind.FLOAT)
        MOMENTS = (Kind.DATE, Kind.DATETIME, Kind.DATETIME_OFFSET)


        @dataclass(frozen=True, eq=False)
        class Field:
            """A column a request reads or writes, and the rules its value follows."""

            name: str
            column: str
            kind: Kind
            nullable: bool
            required: bool
            max_length: int | None = None
            min_length: int | None = None
            pattern: str | None = None
            allow_empty: bool = True
            min: Decimal | None = None
            max: Decimal | None = None
            allow_negative: bool = True
            earliest: dt.datetime | None = None
            latest: dt.datetime | None = None
            allow_future: bool = True
            allow_past: bool = True


        def from_json(value: Any, kind: Kind) -> Any:
            """Converts a value of the request's JSON (None for null) to the kind's Python value; raises ValueError when it is not one."""
            if value is None:
                return None
            if kind is Kind.JSON:
                return dumps(value)
            if isinstance(value, bool):
                if kind is Kind.BOOLEAN:
                    return value
            elif kind is Kind.INTEGER and isinstance(value, int):
                if value in INT64:
                    return value
            elif kind is Kind.DECIMAL and isinstance(value, (int, Decimal)):
                return Decimal(value)
            elif kind is Kind.FLOAT and isinstance(value, (int, Decimal)):
                return to_float(value)
            elif isinstance(value, str) and kind not in NUMBERS and kind is not Kind.BOOLEAN:
                return from_text(value, kind)
            raise ValueError(f"not {DESCRIPTIONS[kind]}")


        def from_text(text: str, kind: Kind) -> Any:
            """Converts text (a route or query parameter, a JSON string) to the kind's Python value; raises ValueError when it is not one."""
            match kind:
                case Kind.STRING | Kind.JSON:
                    return text
                case Kind.INTEGER if INTEGER.fullmatch(text.strip()) and int(text) in INT64:
                    return int(text)
                case Kind.DECIMAL if DECIMAL.fullmatch(text.strip()):
                    return Decimal(text.strip())
                case Kind.FLOAT if FLOAT.fullmatch(text.strip()):
                    return to_float(text)
                case Kind.BOOLEAN if text in ("true", "false", "1", "0"):
                    return text in ("true", "1")
                case Kind.DATE if DATE.fullmatch(text):
                    return dt.date.fromisoformat(text)
                case Kind.TIME if ":" in text:
                    time = dt.time.fromisoformat(text)
                    if time.tzinfo is None:
                        return time
                case Kind.DATETIME:
                    # An offset is dropped by converting to UTC: the column holds no offset.
                    moment = dt.datetime.fromisoformat(text)
                    return moment if moment.tzinfo is None else moment.astimezone(dt.UTC).replace(tzinfo=None)
                case Kind.DATETIME_OFFSET:
                    moment = dt.datetime.fromisoformat(text)
                    return moment if moment.tzinfo is not None else moment.replace(tzinfo=dt.UTC)
                case Kind.UUID:
                    return uuid.UUID(text)
                case Kind.BINARY:
                    return base64.b64decode(text, validate=True)
            raise ValueError(f"not {DESCRIPTIONS[kind]}")


        def to_float(value: int | Decimal | str) -> float:
            """Converts to a finite float; raises ValueError for one too large to hold."""
            try:
                number = float(value)
            except OverflowError:
                raise ValueError("out of range") from None
            if not math.isfinite(number):
                raise ValueError("out of range")
            return number


        def check(field: Field, value: Any) -> list[str]:
            """Checks a value against the field's rules: gives what is wrong with it, nothing when it is fine."""
            problems: list[str] = []
            if field.kind is Kind.STRING:
                if not field.allow_empty and value == "":
                    problems.append("cannot be empty.")
                if field.min_length is not None and len(value) < field.min_length:
                    problems.append(f"is shorter than {field.min_length} characters.")
                if field.max_length is not None and len(value) > field.max_length:
                    problems.append(f"is longer than {field.max_length} characters.")
                if field.pattern is not None and not re.search(field.pattern, value):
                    problems.append("does not have the expected format.")
            elif field.kind in NUMBERS:
                number = Decimal(value)
                if not field.allow_negative and number < 0:
                    problems.append("cannot be negative.")
                if field.min is not None and number < field.min:
                    problems.append(f"is less than {field.min}.")
                if field.max is not None and number > field.max:
                    problems.append(f"is more than {field.max}.")
            elif field.kind in MOMENTS:
                moment = aware(value)
                now = dt.datetime.now(dt.UTC)
                if field.earliest is not None and moment < field.earliest:
                    problems.append(f"is before {field.earliest.isoformat()}.")
                if field.latest is not None and moment > field.latest:
                    problems.append(f"is after {field.latest.isoformat()}.")
                if not field.allow_future and moment > now:
                    problems.append("cannot be in the future.")
                if not field.allow_past and moment < now - dt.timedelta(minutes=1):
                    problems.append("cannot be in the past.")
            return problems


        def to_json(value: Any, kind: Kind) -> Any:
            """Converts a value the driver read (or an insert wrote) to what the answer's JSON holds for the kind."""
            if value is None:
                return None
            match kind:
                case Kind.INTEGER:
                    return int(value)
                case Kind.DECIMAL:
                    return value if isinstance(value, Decimal) else Decimal(str(value))
                case Kind.FLOAT:
                    return float(value)
                case Kind.BOOLEAN:
                    return value.strip().lower() in ("1", "true", "t") if isinstance(value, str) else bool(value)
                case Kind.DATE:
                    return timestamp(value).date().isoformat()
                case Kind.TIME:
                    return clock(value).isoformat()
                case Kind.DATETIME:
                    return timestamp(value).replace(tzinfo=None).isoformat()
                case Kind.DATETIME_OFFSET:
                    return aware(timestamp(value)).isoformat()
                case Kind.UUID:
                    if isinstance(value, (bytes, bytearray)):
                        return str(uuid.UUID(bytes=bytes(value)))
                    return str(value if isinstance(value, uuid.UUID) else uuid.UUID(str(value)))
                case Kind.BINARY:
                    data = value.encode() if isinstance(value, str) else bytes(value)
                    return base64.b64encode(data).decode("ascii")
                case Kind.JSON:
                    text = value.decode() if isinstance(value, (bytes, bytearray)) else value
                    return json.loads(text, parse_float=Decimal) if isinstance(text, str) else text
            return value if isinstance(value, str) else str(value)


        def timestamp(value: Any) -> dt.datetime:
            """Reads a date or timestamp the driver gave as a datetime (SQLite gives text)."""
            if isinstance(value, dt.datetime):
                return value
            if isinstance(value, dt.date):
                return dt.datetime.combine(value, dt.time())
            return dt.datetime.fromisoformat(str(value))


        def clock(value: Any) -> dt.time:
            """Reads a time the driver gave as a time, an interval (MySQL, Oracle), or text (SQLite)."""
            if isinstance(value, dt.time):
                return value.replace(tzinfo=None)
            if isinstance(value, dt.timedelta):
                return (dt.datetime.min + value).time()
            if isinstance(value, dt.datetime):
                return value.time()
            return dt.time.fromisoformat(str(value))


        def aware(value: dt.date) -> dt.datetime:
            """Makes a date or timestamp a moment: one without an offset is taken as UTC."""
            if not isinstance(value, dt.datetime):
                value = dt.datetime.combine(value, dt.time())
            return value if value.tzinfo is not None else value.replace(tzinfo=dt.UTC)


        def dumps(value: Any) -> str:
            """Writes JSON, keeping Decimal values exact numbers."""
            match value:
                case Decimal() if value.is_finite():
                    return str(value)
                case dict():
                    return "{" + ",".join(f"{json.dumps(str(key), ensure_ascii=False)}:{dumps(item)}" for key, item in value.items()) + "}"
                case list() | tuple():
                    return "[" + ",".join(dumps(item) for item in value) + "]"
            return json.dumps(value, ensure_ascii=False, allow_nan=False)

        """";

    private const string WebFile = """"
        """Reads requests and writes answers the same way for every endpoint."""

        import json
        from collections.abc import Mapping, Sequence
        from decimal import Decimal
        from typing import Any

        from fastapi import HTTPException, Request, Response

        from db import placeholder
        from values import DESCRIPTIONS, INTEGER, Field, check, dumps, from_json, from_text, to_json

        # Values a request gives, each with the column it is written to or compared with.
        Values = list[tuple[Field, Any]]


        class Errors:
            """What is wrong with a request, field by field."""

            def __init__(self) -> None:
                self.items: dict[str, list[str]] = {}

            def __bool__(self) -> bool:
                return bool(self.items)

            def add(self, name: str, message: str) -> None:
                self.items.setdefault(name, []).append(message)

            def answer(self) -> Response:
                return answer({"error": "The request is not valid.", "errors": self.items}, 400)


        def reject(constant: str) -> Any:
            raise ValueError(f"{constant} is not JSON")


        async def json_body(request: Request) -> dict[str, Any]:
            """Reads the body, which must be a JSON object; numbers with a fraction stay exact."""
            try:
                body = json.loads(await request.body(), parse_float=Decimal, parse_constant=reject)
            except ValueError:
                raise HTTPException(400, "The body is not JSON.") from None
            if not isinstance(body, dict):
                raise HTTPException(400, "The body must be a JSON object.")
            return body


        def route(request: Request, name: str, field: Field, errors: Errors) -> Any:
            """Reads a route parameter as the field's kind."""
            return text(request.path_params.get(name), name, field, errors)


        def query(request: Request, name: str, field: Field, errors: Errors) -> Any:
            """Reads a query parameter as the field's kind."""
            return text(request.query_params.get(name), name, field, errors)


        def body_value(body: Mapping[str, Any], name: str, field: Field, errors: Errors) -> Any:
            """Reads one body field as the field's kind."""
            if name not in body:
                errors.add(name, "is required.")
                return None
            try:
                return from_json(body[name], field.kind)
            except ValueError:
                errors.add(name, f"must be {DESCRIPTIONS[field.kind]}.")
                return None


        def read(body: Mapping[str, Any], written: Sequence[Field], validated: Sequence[Field], errors: Errors) -> Values:
            """
            Reads the body fields a step writes (those the body has) and checks the
            validated ones: present when required, and within their rules.
            """
            values: Values = []
            for field in [*written, *(f for f in validated if f not in written)]:
                checked = field in validated
                writes = field in written
                if field.name not in body:
                    if checked and field.required:
                        errors.add(field.name, "is required.")
                    continue
                try:
                    value = from_json(body[field.name], field.kind)
                except ValueError:
                    errors.add(field.name, f"must be {DESCRIPTIONS[field.kind]}.")
                    continue
                if value is None:
                    if not field.nullable:
                        errors.add(field.name, "cannot be null.")
                    elif writes:
                        values.append((field, None))
                    continue
                if checked:
                    for problem in check(field, value):
                        errors.add(field.name, problem)
                if writes:
                    values.append((field, value))
            return values


        def filters(request: Request, fields: Sequence[Field], errors: Errors) -> tuple[str, Values]:
            """Reads the filters the query string gives, by equality: the WHERE clause (or nothing) and its values."""
            conditions: list[str] = []
            values: Values = []
            for field in fields:
                if field.name in request.query_params:
                    conditions.append(f"{field.column} = {placeholder(len(values))}")
                    values.append((field, query(request, field.name, field, errors)))
            return (" WHERE " + " AND ".join(conditions) if conditions else ""), values


        def number(request: Request, name: str, fallback: int, maximum: int, errors: Errors) -> int:
            """Reads a whole-number query parameter from 1 to a limit."""
            value = request.query_params.get(name)
            if value is None:
                return fallback
            if INTEGER.fullmatch(value.strip()) and 1 <= int(value) <= maximum:
                return int(value)
            errors.add(name, f"must be a whole number from 1 to {maximum}.")
            return fallback


        def order(request: Request, sorts: Sequence[Field], fallback: str, errors: Errors) -> str:
            """Reads ?sort=column (or -column) into an ORDER BY list that ends with the default order, so pages are stable."""
            value = request.query_params.get("sort", "")
            if not value:
                return fallback
            name = value.lstrip("-")
            field = next((f for f in sorts if f.name == name), None)
            if field is None:
                errors.add("sort", f"can be one of: {', '.join(f.name for f in sorts)}." if sorts else "is not available.")
                return fallback
            rest = [column for column in fallback.split(", ") if column != field.column]
            return ", ".join([f"{field.column} {'DESC' if value.startswith('-') else 'ASC'}", *rest])


        def answer(value: Any, status: int) -> Response:
            """Answers with the value as JSON, or with no body for 204 or nothing to send."""
            if status == 204 or value is None:
                return Response(status_code=status)
            return Response(dumps(value), status, media_type="application/json")


        def error(message: str, status: int, headers: Mapping[str, str] | None = None) -> Response:
            return Response(dumps({"error": message}), status, headers, media_type="application/json")


        def not_found() -> Response:
            return error("Not found.", 404)


        def bad(message: str) -> Response:
            return error(message, 400)


        def echo(values: Values) -> dict[str, Any]:
            """The values an insert wrote, as its answer when the row cannot be read back."""
            return {field.name: to_json(value, field.kind) for field, value in values}


        def value_of(values: Values, field: Field) -> Any:
            """The value the body gave a field, or None."""
            return next((value for written, value in values if written is field), None)


        def text(value: str | None, name: str, field: Field, errors: Errors) -> Any:
            if value is None:
                errors.add(name, "is required.")
                return None
            try:
                return from_text(value, field.kind)
            except ValueError:
                errors.add(name, f"must be {DESCRIPTIONS[field.kind]}.")
                return None

        """";
}
