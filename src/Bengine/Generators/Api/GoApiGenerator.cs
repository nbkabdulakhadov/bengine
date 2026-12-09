namespace Bengine.Generators.Api;

using System.Globalization;
using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Flows;
using Bengine.Models.Flows;
using Bengine.Validation;

/// <summary>
/// Generates a Go API on the standard library: <c>net/http</c> with Go 1.22 routing
/// patterns, and <c>database/sql</c> with a driver for the database it talks to
/// (pure Go for every database, SQLite included).
/// </summary>
public sealed class GoApiGenerator : ApiGeneratorBase
{
    // The version the go.mod states: the one the drivers below need.
    private const string GoVersion = "1.25";

    // The exported names the shared Go files declare: a table's type takes another name.
    private static readonly HashSet<string> ExportedRuntime = new(StringComparer.Ordinal)
    {
        "Kind", "KindString", "KindInteger", "KindDecimal", "KindFloat", "KindBoolean", "KindDate", "KindTime",
        "KindDateTime", "KindDateTimeOffset", "KindUUID", "KindBinary", "KindJSON", "Field", "Rules", "Errors",
        "Value", "Text", "Integer", "Decimal", "Float", "Boolean", "Date", "Time", "DateTime", "DateTimeOffset",
        "UUID", "Binary", "JSON",
    };

    // The unexported names the shared Go files declare, and the variables every handler has:
    // a handler's input variables take other names, so none hides one of these.
    private static readonly HashSet<string> HandlerScope = new(StringComparer.Ordinal)
    {
        "w", "r", "body", "problem", "errs", "err", "values", "fields", "written", "validated", "list", "items",
        "row", "found", "n", "stmt", "params", "conn", "key", "db", "schema", "probe", "routeValue", "queryValue",
        "bodyValue", "bodyValues", "textValue", "queryRows", "queryRow", "readBody", "query", "exec", "update",
        "insert", "listing", "object", "valueOf", "valuesOf", "fieldValue", "answer", "bad", "notFound", "args",
        "arg", "placeholder", "pageClause", "newPage", "pageOf", "handle", "health", "env", "routes",
    };

    // Words Go writes in capitals in a name (user_id → UserID).
    private static readonly HashSet<string> Initialisms = new(StringComparer.OrdinalIgnoreCase)
    {
        "api", "html", "http", "id", "ip", "json", "sql", "uri", "url", "uuid", "xml",
    };

    /// <inheritdoc />
    public override Language Language => Language.Go;

    /// <inheritdoc />
    public override ApiFramework Framework => ApiFramework.NetHttp;

    /// <inheritdoc />
    public override string Tool => "go";

    /// <inheritdoc />
    public override IReadOnlyList<DatabaseProvider> Providers { get; } =
        [DatabaseProvider.PostgreSql, DatabaseProvider.SqlServer, DatabaseProvider.MySql, DatabaseProvider.Sqlite, DatabaseProvider.Oracle];

    /// <inheritdoc />
    protected override PlaceholderStyle PlaceholdersFor(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.PostgreSql => PlaceholderStyle.Dollar,
        DatabaseProvider.SqlServer => PlaceholderStyle.AtNamed,
        DatabaseProvider.Oracle => PlaceholderStyle.ColonNamed,
        _ => PlaceholderStyle.Question,
    };

    /// <inheritdoc />
    protected override IReadOnlyList<ProjectCommand> Setup(ApiPlan plan, string name) =>
    [
        new ProjectCommand { Program = "go", Arguments = ["mod", "tidy"] },
        new ProjectCommand { Program = "go", Arguments = ["build", "-o", "app", "."] },
    ];

    /// <inheritdoc />
    protected override ProjectCommand Start(ApiPlan plan, string name) => new() { Program = "./app" };

    /// <inheritdoc />
    protected override IEnumerable<ProjectFile> Render(ApiPlan plan, string name)
    {
        var names = new Names(plan);
        yield return File("go.mod", GoMod(plan, name));
        yield return File("main.go", Go(MainFile).Replace("__NAME__", name).Replace("__SCHEMA__", Comment(plan.Name)));
        yield return File("values.go", Go(ValuesFile));
        yield return File("http.go", Go(HttpFile));
        yield return File("statements.go", Go(StatementsFile));
        yield return File("db.go", Db(plan));
        yield return File("models.go", Models(plan, names));
        yield return File("endpoints.go", Endpoints(plan, names));
    }

    private static ProjectFile File(string path, string content) => new() { Path = path, Content = content };

    private static string GoMod(ApiPlan plan, string name)
    {
        IReadOnlyList<(string Module, string Version)> requires = plan.Provider switch
        {
            DatabaseProvider.PostgreSql => [("github.com/jackc/pgx/v5", "v5.13.0")],
            DatabaseProvider.SqlServer =>
            [
                ("github.com/golang-sql/civil", "v0.0.0-20220223132316-b832511892a9"),
                ("github.com/microsoft/go-mssqldb", "v1.12.0"),
            ],
            DatabaseProvider.MySql => [("github.com/go-sql-driver/mysql", "v1.11.0")],
            DatabaseProvider.Oracle => [("github.com/sijms/go-ora/v2", "v2.9.0")],
            _ => [("modernc.org/sqlite", "v1.59.0")],
        };

        var text = new StringBuilder($"module {name}\n\ngo {GoVersion}\n\n");
        if (requires.Count == 1)
        {
            text.Append($"require {requires[0].Module} {requires[0].Version}\n");
        }
        else
        {
            text.Append("require (\n");
            foreach (var (module, version) in requires)
            {
                text.Append($"\t{module} {version}\n");
            }

            text.Append(")\n");
        }

        return text.ToString();
    }

    private static string Db(ApiPlan plan)
    {
        var p = plan.Provider;
        var std = new List<string> { "context", "database/sql", "errors", "fmt" };
        List<(string Path, string? Alias)> external;
        string open;
        string conflict;
        string uuid = """
            // uuidFromBytes reads a UUID the database gives as 16 bytes.
            func uuidFromBytes(b []byte) [16]byte {
                var u [16]byte
                copy(u[:], b)
                return u
            }
            """;
        var extra = string.Empty;
        var named = plan.Placeholders is PlaceholderStyle.AtNamed or PlaceholderStyle.ColonNamed;

        // How each kind is bound where the driver does not take the value as it is.
        var binds = new Dictionary<ApiValueKind, string>
        {
            [ApiValueKind.String] = "v.V",
            [ApiValueKind.Integer] = "v.V",
            [ApiValueKind.Decimal] = "v.V",
            [ApiValueKind.Float] = "v.V",
            [ApiValueKind.Boolean] = "v.V",
            [ApiValueKind.Date] = "v.V",
            [ApiValueKind.Time] = "clockText(v.V)",
            [ApiValueKind.DateTime] = "v.V",
            [ApiValueKind.DateTimeOffset] = "v.V",
            [ApiValueKind.Uuid] = "uuidText(v.V)",
            [ApiValueKind.Binary] = "v.V",
            [ApiValueKind.Json] = "string(v.V)",
        };

        switch (p)
        {
            case DatabaseProvider.PostgreSql:
                std.AddRange(["net", "net/url", "strconv", "strings"]);
                external = [("github.com/jackc/pgx/v5/pgconn", null), ("github.com/jackc/pgx/v5/stdlib", "_")];
                open = """
                    dsn := url.URL{
                        Scheme: "postgres",
                        User:   url.UserPassword(env("DB_USER", "postgres"), env("DB_PASSWORD", "")),
                        Host:   net.JoinHostPort(env("DB_HOST", "localhost"), env("DB_PORT", "5432")),
                        Path:   "/" + env("DB_NAME", "postgres"),
                    }
                    return sql.Open("pgx", dsn.String())
                    """;
                conflict = """
                    var e *pgconn.PgError
                    return errors.As(err, &e) && strings.HasPrefix(e.Code, "23")
                    """;
                break;

            case DatabaseProvider.SqlServer:
                std.AddRange(["net", "net/url", "slices", "strconv", "time"]);
                external = [("github.com/golang-sql/civil", null), ("github.com/microsoft/go-mssqldb", "mssql")];
                open = """
                    query := url.Values{"database": {env("DB_NAME", "master")}, "TrustServerCertificate": {"true"}}
                    dsn := url.URL{
                        Scheme:   "sqlserver",
                        User:     url.UserPassword(env("DB_USER", "sa"), env("DB_PASSWORD", "")),
                        Host:     net.JoinHostPort(env("DB_HOST", "localhost"), env("DB_PORT", "1433")),
                        RawQuery: query.Encode(),
                    }
                    return sql.Open("sqlserver", dsn.String())
                    """;
                conflict = """
                    var e mssql.Error
                    if !errors.As(err, &e) {
                        return false
                    }
                    switch e.Number {
                    case 2627, 2601, 547, 515:
                        return true
                    }
                    return false
                    """;
                uuid = """
                    // uuidFromBytes reads a UUID SQL Server gives as 16 bytes, the first three
                    // groups of which it keeps little-endian.
                    func uuidFromBytes(b []byte) [16]byte {
                        var u [16]byte
                        copy(u[:], b)
                        slices.Reverse(u[0:4])
                        slices.Reverse(u[4:6])
                        slices.Reverse(u[6:8])
                        return u
                    }
                    """;
                binds[ApiValueKind.Date] = "civil.DateOf(v.V)";
                binds[ApiValueKind.Time] = "civil.TimeOf(time.Time{}.Add(v.V))";
                binds[ApiValueKind.DateTime] = "civil.DateTimeOf(v.V)";
                break;

            case DatabaseProvider.MySql:
                std.AddRange(["net", "time"]);
                external = [("github.com/go-sql-driver/mysql", null)];
                open = """
                    cfg := mysql.NewConfig()
                    cfg.Net = "tcp"
                    cfg.Addr = net.JoinHostPort(env("DB_HOST", "localhost"), env("DB_PORT", "3306"))
                    cfg.DBName = env("DB_NAME", "")
                    cfg.User = env("DB_USER", "root")
                    cfg.Passwd = env("DB_PASSWORD", "")
                    cfg.ParseTime = true
                    // An update that changes nothing still counts the row it found.
                    cfg.ClientFoundRows = true
                    // Timestamps with an offset are kept in UTC.
                    cfg.Params = map[string]string{"time_zone": "'+00:00'"}
                    connector, err := mysql.NewConnector(cfg)
                    if err != nil {
                        return nil, err
                    }
                    return sql.OpenDB(connector), nil
                    """;
                conflict = """
                    var e *mysql.MySQLError
                    if !errors.As(err, &e) {
                        return false
                    }
                    switch e.Number {
                    case 1062, 1451, 1452, 1048, 1364:
                        return true
                    }
                    return false
                    """;
                binds[ApiValueKind.Date] = "v.V.Format(time.DateOnly)";
                break;

            case DatabaseProvider.Oracle:
                std.AddRange(["strconv", "time", "unicode/utf8"]);
                external = [("github.com/sijms/go-ora/v2", "ora"), ("github.com/sijms/go-ora/v2/network", null)];
                open = """
                    port, err := strconv.Atoi(env("DB_PORT", "1521"))
                    if err != nil {
                        return nil, fmt.Errorf("DB_PORT: %w", err)
                    }
                    dsn := ora.BuildUrl(env("DB_HOST", "localhost"), port, env("DB_NAME", "FREEPDB1"), env("DB_USER", "system"), env("DB_PASSWORD", ""), nil)
                    return sql.Open("oracle", dsn)
                    """;
                conflict = """
                    var e *network.OracleError
                    if !errors.As(err, &e) {
                        return false
                    }
                    switch e.ErrCode {
                    case 1, 2291, 2292, 1400:
                        return true
                    }
                    return false
                    """;
                extra = """

                    // oracleText binds a string, as a CLOB when it is too long for a VARCHAR2.
                    func oracleText(s string) any {
                        if utf8.RuneCountInString(s) > 2000 {
                            return ora.Clob{String: s, Valid: true}
                        }
                        return s
                    }
                    """;
                binds[ApiValueKind.String] = "oracleText(v.V)";
                binds[ApiValueKind.Json] = "oracleText(string(v.V))";
                binds[ApiValueKind.Boolean] = "boolNumber(v.V)";
                binds[ApiValueKind.Date] = "ora.TimeStamp(v.V)";
                binds[ApiValueKind.DateTime] = "ora.TimeStamp(v.V)";
                binds[ApiValueKind.DateTimeOffset] = "ora.TimeStampTZ(v.V)";
                binds[ApiValueKind.Time] = "\"+00 \" + time.Time{}.Add(v.V).Format(\"15:04:05.000000\")";
                binds[ApiValueKind.Uuid] = "v.V[:]";
                break;

            default:
                std.AddRange(["time"]);
                external = [("modernc.org/sqlite", null), ("modernc.org/sqlite/lib", "sqlite3")];
                open = """
                    // Every connection of the pool checks foreign keys, and waits for a lock
                    // rather than failing at once.
                    return sql.Open("sqlite", env("DB_PATH", "app.db")+"?_pragma=foreign_keys(1)&_pragma=busy_timeout(5000)")
                    """;
                conflict = """
                    var e *sqlite.Error
                    return errors.As(err, &e) && e.Code()&0xff == sqlite3.SQLITE_CONSTRAINT
                    """;
                binds[ApiValueKind.Boolean] = "boolNumber(v.V)";
                binds[ApiValueKind.Date] = "v.V.Format(time.DateOnly)";
                binds[ApiValueKind.DateTime] = "v.V.Format(\"2006-01-02 15:04:05.9999999\")";
                binds[ApiValueKind.DateTimeOffset] = "v.V.Format(\"2006-01-02 15:04:05.9999999-07:00\")";
                break;
        }

        if (binds.ContainsValue("boolNumber(v.V)"))
        {
            extra += """

                // boolNumber binds true as 1 and false as 0.
                func boolNumber(b bool) int64 {
                    if b {
                        return 1
                    }
                    return 0
                }
                """;
        }

        var placeholder = plan.Placeholders switch
        {
            PlaceholderStyle.Dollar => "return \"$\" + strconv.Itoa(i+1)",
            PlaceholderStyle.AtNamed => "return \"@p\" + strconv.Itoa(i)",
            PlaceholderStyle.ColonNamed => "return \":p\" + strconv.Itoa(i)",
            _ => "return \"?\"",
        };
        var bind = named ? "params[i] = sql.Named(\"p\"+strconv.Itoa(i), arg(v))" : "params[i] = arg(v)";
        var page = plan.Paging == ApiPaging.OffsetFetch
            ? "return fmt.Sprintf(\" OFFSET %d ROWS FETCH NEXT %d ROWS ONLY\", offset, limit)"
            : "return fmt.Sprintf(\" LIMIT %d OFFSET %d\", limit, offset)";

        var text = new StringBuilder("package main\n\n");
        Imports(text, std, external);
        text.Append("// db is the pool of connections the endpoints share.\n");
        text.Append("var db *sql.DB\n\n");
        text.Append("// schema creates the tables, indexes, sequences, and views, in order.\n");
        text.Append("var schema = []string{\n");
        foreach (var statement in plan.SchemaStatements)
        {
            text.Append('\t').Append(Lit(statement)).Append(",\n");
        }

        text.Append("}\n\n");
        text.Append("// probe fails when the schema has not been created yet.\n");
        text.Append($"const probe = {Lit(plan.SchemaProbe)}\n\n");
        text.Append("// openDB opens the pool, from the DB_* environment variables.\n");
        text.Append("func openDB() (*sql.DB, error) {\n").Append(Indent(open, 1)).Append("}\n\n");
        text.Append("// placeholder writes the parameter at an index, from 0, as the driver reads it.\n");
        text.Append("func placeholder(i int) string {\n").Append(Indent(placeholder, 1)).Append("}\n\n");
        text.Append("// args binds values to a statement's parameters, in order.\n");
        text.Append("func args(values ...Value) []any {\n");
        text.Append("\tparams := make([]any, len(values))\n");
        text.Append("\tfor i, v := range values {\n");
        text.Append("\t\t").Append(bind).Append('\n');
        text.Append("\t}\n");
        text.Append("\treturn params\n");
        text.Append("}\n\n");
        text.Append("// arg converts a value to what the driver writes to its column; NULL is nil.\n");
        text.Append("func arg(v Value) any {\n");
        text.Append("\tif v.IsNull() {\n\t\treturn nil\n\t}\n");
        text.Append("\tswitch v := v.(type) {\n");
        foreach (var (kind, expression) in binds)
        {
            text.Append($"\tcase {GoType(kind)}:\n\t\treturn {expression}\n");
        }

        text.Append("\t}\n");
        text.Append("\treturn nil\n");
        text.Append("}\n\n");
        text.Append("// pageClause limits a query to a page.\n");
        text.Append("func pageClause(limit, offset int64) string {\n").Append(Indent(page, 1)).Append("}\n\n");
        text.Append("// isConflict reports whether the database refused a change for a constraint:\n");
        text.Append("// a duplicate, a missing reference, a NULL.\n");
        text.Append("func isConflict(err error) bool {\n").Append(Indent(conflict, 1)).Append("}\n\n");
        text.Append(Go(uuid)).Append('\n');
        text.Append(Go(SchemaFunctions));
        if (extra.Length > 0)
        {
            text.Append(Go(extra));
        }

        return text.ToString();
    }

    private static string Models(ApiPlan plan, Names names)
    {
        var text = new StringBuilder("package main\n\n");
        var patterns = plan.Entities.Any(e => e.Fields.Any(f => f.Validation.String?.Pattern is not null));
        Imports(text, patterns ? ["database/sql", "regexp"] : ["database/sql"], []);

        foreach (var entity in plan.Entities)
        {
            var type = names.Type(entity);
            var members = names.Members(entity);
            var fields = names.Fields(entity);
            var table = Comment(entity.Table.Name);
            var tagged = entity.Fields.All(f => IsJsonTag(f.Name));
            var types = entity.Fields.Select(f => GoType(f.Kind)).ToList();
            var memberWidth = members.Max(m => m.Length) + 1;
            var typeWidth = types.Max(t => t.Length) + 1;

            text.Append($"// {type} is a row of {table}.\n");
            text.Append($"type {type} struct {{\n");
            for (var i = 0; i < entity.Fields.Count; i++)
            {
                text.Append('\t').Append(members[i].PadRight(memberWidth));
                text.Append(tagged ? $"{types[i].PadRight(typeWidth)}`json:\"{entity.Fields[i].Name}\"`" : types[i]);
                text.Append('\n');
            }

            text.Append("}\n\n");
            if (!tagged)
            {
                text.Append("// MarshalJSON writes the row keyed by its column names, which struct tags cannot all hold.\n");
                text.Append($"func (row {type}) MarshalJSON() ([]byte, error) {{\n");
                text.Append("\treturn object{\n");
                for (var i = 0; i < entity.Fields.Count; i++)
                {
                    text.Append($"\t\t{{{fields}.{members[i]}, row.{members[i]}}},\n");
                }

                text.Append("\t}.MarshalJSON()\n");
                text.Append("}\n\n");
            }

            text.Append($"// {fields} are the columns of {table} as requests read and write them.\n");
            text.Append($"var {fields} = struct {{\n");
            text.Append('\t').Append(string.Join(", ", members)).Append(" *Field\n");
            text.Append("}{\n");
            foreach (var field in entity.Fields)
            {
                text.Append('\t').Append(FieldDefinition(field)).Append(",\n");
            }

            text.Append("}\n\n");
            text.Append($"// {names.Scan(entity)} reads a row of {table}, its columns selected in order.\n");
            text.Append($"func {names.Scan(entity)}(rows *sql.Rows) ({type}, error) {{\n");
            text.Append($"\tvar row {type}\n");
            text.Append($"\terr := rows.Scan({string.Join(", ", members.Select(m => "&row." + m))})\n");
            text.Append("\treturn row, err\n");
            text.Append("}\n");
            if (entity != plan.Entities[^1])
            {
                text.Append('\n');
            }
        }

        return text.ToString();
    }

    private static string Endpoints(ApiPlan plan, Names names)
    {
        var text = new StringBuilder("package main\n\n");
        var outKey = plan.Endpoints.Any(e => e.Insert?.Mode == ApiInsertMode.ReturningInto);
        Imports(text, outKey ? ["database/sql", "net/http"] : ["net/http"], []);
        text.Append("// routes maps the health check, and each flow to its endpoint.\n");
        text.Append("func routes(mux *http.ServeMux) {\n");
        if (!plan.Endpoints.Any(e => e.Method == HttpVerb.Get && e.Route == "/health"))
        {
            text.Append("\tmux.HandleFunc(\"GET /health\", health)\n");
        }

        foreach (var endpoint in plan.Endpoints)
        {
            var route = endpoint.Route == "/" ? "/{$}" : endpoint.Route;
            text.Append($"\tmux.HandleFunc({Lit($"{endpoint.Method.ToString().ToUpperInvariant()} {route}")}, handle({names.Handler(endpoint)}))\n");
        }

        text.Append("}\n");
        foreach (var endpoint in plan.Endpoints)
        {
            text.Append('\n');
            Handler(text, endpoint, names);
        }

        return text.ToString();
    }

    private static void Handler(StringBuilder text, ApiEndpoint endpoint, Names names)
    {
        var entity = endpoint.Entity;
        string FieldRef(ApiField field) => names.FieldRef(entity, field);
        void Line(int depth, string line) => text.Append('\t', depth).Append(line).Append('\n');
        void Fail(string condition, string result)
        {
            Line(1, $"if {condition} {{");
            Line(2, $"return {result}");
            Line(1, "}");
        }

        var name = names.Handler(endpoint);
        var status = Status(endpoint.Status);
        var scan = names.Scan(entity);
        var reads = endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Body);

        text.Append($"// {name} runs {Comment(endpoint.Flow.Name)}: {endpoint.Method.ToString().ToUpperInvariant()} {Comment(endpoint.Route)}.\n");
        text.Append($"func {name}(w http.ResponseWriter, r *http.Request) error {{\n");
        if (reads)
        {
            Line(1, "body, problem := readBody(r)");
            Fail("problem != \"\"", "bad(w, problem)");
        }

        Line(1, "errs := Errors{}");
        var inputs = new Dictionary<FlowValue, string>();
        var taken = new HashSet<string>(HandlerScope.Concat(names.PackageNames), StringComparer.Ordinal);
        foreach (var input in endpoint.Inputs)
        {
            var source = input.Value.Source.ToString().ToLowerInvariant();
            var variable = Unique(source + GoName(input.Value.Name, "P"), taken);
            inputs[input.Value] = variable;
            var reader = input.Value.Source switch
            {
                FlowValueSource.Route => $"routeValue(r, {Lit(RouteName(endpoint, input.Value.Name))}, {FieldRef(input.Field)}, errs)",
                FlowValueSource.Query => $"queryValue(r, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errs)",
                _ => $"bodyValue(body, {Lit(input.Value.Name)}, {FieldRef(input.Field)}, errs)",
            };
            Line(1, $"{variable} := {reader}");
        }

        string Args(ApiStatement statement, string? key = null) => statement.Parameters.Count == 0
            ? string.Empty
            : ", args(" + string.Join(", ", statement.Parameters.Select(p => p.Value is null ? key : inputs[p.Value])) + ")...";
        string Fields(IEnumerable<ApiField> fields) => fields.Any() ? "[]*Field{" + string.Join(", ", fields.Select(FieldRef)) + "}" : "nil";
        void Errors() => Fail("len(errs) > 0", "errs.answer(w)");
        void Found(string orElse)
        {
            Fail("err != nil", "err");
            Fail("!found", orElse);
            Line(1, $"return answer(w, {status}, row)");
        }

        void ReadValues()
        {
            if (endpoint.Validate.SequenceEqual(endpoint.Body))
            {
                Line(1, $"fields := {Fields(endpoint.Body)}");
                Line(1, "values := bodyValues(body, fields, fields, errs)");
            }
            else
            {
                Line(1, $"written := {Fields(endpoint.Body)}");
                Line(1, $"validated := {Fields(endpoint.Validate)}");
                Line(1, "values := bodyValues(body, written, validated, errs)");
            }

            Errors();
        }

        switch (endpoint.Kind)
        {
            case FlowStepKind.List:
                var list = endpoint.List!;
                Line(1, "list := listing{");
                Keyed(text, 2,
                [
                    ("query", Lit(list.Select)),
                    ("filters", Fields(list.Filters)),
                    ("sorts", Fields(list.Sorts)),
                    ("order", Lit(list.DefaultOrder)),
                    ("pageSize", list.PageSize.ToString(CultureInfo.InvariantCulture)),
                ]);
                Line(1, "}.read(r, errs)");
                Errors();
                Line(1, $"items, err := queryRows(r.Context(), db, {scan}, list.size+1, list.query, list.args...)");
                Fail("err != nil", "err");
                Line(1, $"return answer(w, {status}, newPage(items, list.page, list.size))");
                break;

            case FlowStepKind.Find:
                Errors();
                Line(1, $"row, found, err := queryRow(r.Context(), db, {scan}, {Lit(endpoint.Find!.Sql)}{Args(endpoint.Find)})");
                Found("notFound(w)");
                break;

            case FlowStepKind.Delete:
                Errors();
                Line(1, $"n, err := exec(r.Context(), db, {Lit(endpoint.Delete!.Sql)}{Args(endpoint.Delete)})");
                Fail("err != nil", "err");
                Fail("n == 0", "notFound(w)");
                Line(1, $"return answer(w, {status}, nil)");
                break;

            case FlowStepKind.Update:
                ReadValues();
                Fail("len(values) == 0", $"bad(w, {Lit("The body has none of the fields this update writes: " + string.Join(", ", endpoint.Body.Select(f => f.Name)) + ".")})");
                var match = string.Join(", ", endpoint.Match.Select(m => $"fieldValue{{{FieldRef(m.Field)}, {inputs[m.Value]}}}"));
                Line(1, $"stmt, params := update({Lit(endpoint.UpdatePrefix!)}, values, {match})");
                Line(1, "n, err := exec(r.Context(), db, stmt, params...)");
                Fail("err != nil", "err");
                Fail("n == 0", "notFound(w)");
                Line(1, $"row, found, err := queryRow(r.Context(), db, {scan}, {Lit(endpoint.Find!.Sql)}{Args(endpoint.Find)})");
                Found("notFound(w)");
                break;

            case FlowStepKind.Insert:
                var insert = endpoint.Insert!;
                ReadValues();
                Line(1, "stmt, params := insert{");
                var parts = new List<(string Key, string Value)> { ("into", Lit(insert.Into)) };
                if (insert.Output.Length > 0)
                {
                    parts.Add(("output", Lit(insert.Output)));
                }

                parts.Add(("empty", Lit(insert.Empty)));
                if (insert.Returning.Length > 0)
                {
                    parts.Add(("returning", Lit(insert.Returning)));
                }

                Keyed(text, 2, parts);
                Line(1, "}.statement(values)");
                var echo = $"answer(w, {status}, object(values))";
                switch (insert.Mode)
                {
                    case ApiInsertMode.Returning:
                        Line(1, $"row, found, err := queryRow(r.Context(), db, {scan}, stmt, params...)");
                        Found(echo);
                        break;

                    case ApiInsertMode.Echo:
                        Fail("_, err := exec(r.Context(), db, stmt, params...); err != nil", "err");
                        Line(1, $"return {echo}");
                        break;

                    case ApiInsertMode.LastInsertId:
                        // LAST_INSERT_ID() is the connection's: the read back runs on the insert's.
                        Line(1, "conn, err := db.Conn(r.Context())");
                        Fail("err != nil", "err");
                        Line(1, "defer conn.Close()");
                        Fail("_, err := exec(r.Context(), conn, stmt, params...); err != nil", "err");
                        Line(1, $"row, found, err := queryRow(r.Context(), conn, {scan}, {Lit(insert.ReadBack!.Sql)}{Args(insert.ReadBack)})");
                        Found(echo);
                        break;

                    case ApiInsertMode.ReturningInto:
                        Line(1, "var key int64");
                        Fail("_, err := exec(r.Context(), db, stmt, append(params, sql.Named(\"key\", sql.Out{Dest: &key}))...); err != nil", "err");
                        Line(1, $"row, found, err := queryRow(r.Context(), db, {scan}, {Lit(insert.ReadBack!.Sql)}{Args(insert.ReadBack, "Integer{V: key, Valid: true}")})");
                        Found(echo);
                        break;

                    default:
                        var readBack = insert.ReadBack!;
                        var keys = string.Join(", ", readBack.Parameters.Select(k => $"valueOf(values, {FieldRef(k.Field)})"));
                        Fail("_, err := exec(r.Context(), db, stmt, params...); err != nil", "err");
                        Line(1, $"row, found, err := queryRow(r.Context(), db, {scan}, {Lit(readBack.Sql)}, args({keys})...)");
                        Found(echo);
                        break;
                }

                break;
        }

        text.Append("}\n");
    }

    // Writes the elements of a keyed composite literal one per line, the values in
    // a column as gofmt aligns them (every key here is short, and every value one line).
    private static void Keyed(StringBuilder text, int depth, IReadOnlyList<(string Key, string Value)> pairs)
    {
        var width = pairs.Max(p => p.Key.Length) + 2;
        foreach (var (key, value) in pairs)
        {
            text.Append('\t', depth).Append((key + ":").PadRight(width)).Append(value).Append(",\n");
        }
    }

    private static void Imports(StringBuilder text, IEnumerable<string> std, IEnumerable<(string Path, string? Alias)> external)
    {
        var lines = std.Order(StringComparer.Ordinal).Select(s => $"\"{s}\"").ToList();
        var others = external.OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => e.Alias is null ? $"\"{e.Path}\"" : $"{e.Alias} \"{e.Path}\"").ToList();
        if (lines.Count + others.Count == 1)
        {
            text.Append("import ").Append(lines.Concat(others).Single()).Append("\n\n");
            return;
        }

        text.Append("import (\n");
        foreach (var line in lines)
        {
            text.Append('\t').Append(line).Append('\n');
        }

        if (lines.Count > 0 && others.Count > 0)
        {
            text.Append('\n');
        }

        foreach (var line in others)
        {
            text.Append('\t').Append(line).Append('\n');
        }

        text.Append(")\n\n");
    }

    private static string FieldDefinition(ApiField field)
    {
        var parts = new List<string> { $"Name: {Lit(field.Name)}", $"Column: {Lit(field.Quoted)}", $"Kind: Kind{KindName(field.Kind)}" };
        if (field.Nullable)
        {
            parts.Add("Nullable: true");
        }

        if (field.Required)
        {
            parts.Add("Required: true");
        }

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
            rules.Add($"MaxLength: ptr({max})");
        }

        if (validation.String is { } text)
        {
            if (text.MinLength is { } min)
            {
                rules.Add($"MinLength: ptr({min})");
            }

            if (text.Pattern is { } pattern)
            {
                rules.Add($"Pattern: regexp.MustCompile({Lit(pattern)})");
            }

            if (!text.AllowEmpty)
            {
                rules.Add("NotEmpty: true");
            }
        }

        if (validation.Numeric is { } numeric)
        {
            if (numeric.MinValue is { } least)
            {
                rules.Add($"Min: ptr({Float(least)})");
            }

            if (numeric.MaxValue is { } most)
            {
                rules.Add($"Max: ptr({Float(most)})");
            }

            if (!numeric.AllowNegative)
            {
                rules.Add("NotNegative: true");
            }
        }

        if (validation.Date is { } date)
        {
            if (date.MinValue is { } earliest)
            {
                rules.Add($"Earliest: instant({Lit(earliest.ToString("O", CultureInfo.InvariantCulture))})");
            }

            if (date.MaxValue is { } latest)
            {
                rules.Add($"Latest: instant({Lit(latest.ToString("O", CultureInfo.InvariantCulture))})");
            }

            if (!date.AllowFuture)
            {
                rules.Add("NotFuture: true");
            }

            if (!date.AllowPast)
            {
                rules.Add("NotPast: true");
            }
        }

        if (rules.Count > 0)
        {
            parts.Add("Rules: Rules{" + string.Join(", ", rules) + "}");
        }

        return "&Field{" + string.Join(", ", parts) + "}";
    }

    // A decimal as a Go float constant (150 → 150.0).
    private static string Float(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text : text + ".0";
    }

    private static string KindName(ApiValueKind kind) => kind switch
    {
        ApiValueKind.Uuid => "UUID",
        ApiValueKind.Json => "JSON",
        _ => kind.ToString(),
    };

    private static string GoType(ApiValueKind kind) => kind switch
    {
        ApiValueKind.String => "Text",
        ApiValueKind.Uuid => "UUID",
        ApiValueKind.Json => "JSON",
        _ => kind.ToString(),
    };

    private static string Status(int status) => status switch
    {
        200 => "http.StatusOK",
        201 => "http.StatusCreated",
        202 => "http.StatusAccepted",
        204 => "http.StatusNoContent",
        _ => status.ToString(CultureInfo.InvariantCulture),
    };

    // The route's own spelling of a parameter: r.PathValue matches names exactly.
    private static string RouteName(ApiEndpoint endpoint, string name) =>
        FlowRoute.Parameters(endpoint.Route).FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)) ?? name;

    // A name Go exports, in words of ASCII letters and digits (created_at → CreatedAt, user_id → UserID).
    private static string GoName(string name, string prefix)
    {
        var words = name.ToSnakeCase()
            .Split('_')
            .Select(w => new string([.. w.Where(char.IsAsciiLetterOrDigit)]))
            .Where(w => w.Length > 0)
            .Select(w => Initialisms.Contains(w) ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());
        var result = string.Concat(words);
        return result.Length == 0 || char.IsAsciiDigit(result[0]) ? prefix + result : result;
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

    // Whether encoding/json takes the name as a struct tag's key.
    private static bool IsJsonTag(string name) =>
        name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || "!#$%&()*+-./:;<=>?@[]^_{|}~ ".Contains(c));

    private static string Comment(string text) => text.Replace("\r", " ").Replace("\n", " ");

    // Indents Go code written with four spaces per level by tabs, as gofmt does.
    private static string Go(string code)
    {
        var text = new StringBuilder();
        foreach (var line in code.ReplaceLineEndings("\n").Split('\n'))
        {
            var spaces = line.Length - line.TrimStart(' ').Length;
            text.Append('\t', spaces / 4).Append(line.AsSpan(spaces / 4 * 4)).Append('\n');
        }

        return text.ToString(0, text.Length - 1) + (code.EndsWith('\n') ? string.Empty : "\n");
    }

    private static string Indent(string code, int depth)
    {
        var text = new StringBuilder();
        foreach (var line in Go(code).TrimEnd('\n').Split('\n'))
        {
            text.Append(line.Length == 0 ? string.Empty : new string('\t', depth)).Append(line).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Writes a Go string literal: interpreted when it needs no escapes, otherwise raw when it can be.</summary>
    private static string Lit(string value)
    {
        var plain = value.All(c => c >= ' ' && c != '"' && c != '\\' && c != '\u007f');
        if (!plain && !value.Contains('`') && value.All(c => c is '\n' or '\t' || (c >= ' ' && c != '\u007f')))
        {
            return "`" + value + "`";
        }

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
                _ when c < ' ' || c == '\u007f' => $"\\x{(int)c:x2}",
                _ => c.ToString(),
            });
        }

        return text.Append('"').ToString();
    }

    /// <summary>The Go names of a plan's tables, columns, and handlers, unique where Go needs them to be.</summary>
    private sealed class Names
    {
        private readonly Dictionary<ApiEntity, string> _types = [];
        private readonly Dictionary<ApiEntity, IReadOnlyList<string>> _members = [];
        private readonly Dictionary<ApiEndpoint, string> _handlers = [];

        public Names(ApiPlan plan)
        {
            var types = new HashSet<string>(ExportedRuntime, StringComparer.Ordinal);
            foreach (var entity in plan.Entities)
            {
                _types[entity] = Unique(ExportedRuntime.Contains(entity.TypeName) ? entity.TypeName + "Row" : entity.TypeName, types);

                // A row type with a MarshalJSON method cannot have a field of that name.
                var members = new HashSet<string>(StringComparer.Ordinal) { "MarshalJSON" };
                _members[entity] = [.. entity.Fields.Select(f => Unique(GoName(f.Name, "Column"), members))];
            }

            var handlers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var endpoint in plan.Endpoints)
            {
                _handlers[endpoint] = Unique("handle" + endpoint.Handler.ToPascalCase(), handlers);
            }
        }

        public string Type(ApiEntity entity) => _types[entity];

        public IReadOnlyList<string> Members(ApiEntity entity) => _members[entity];

        public string Fields(ApiEntity entity) => char.ToLowerInvariant(_types[entity][0]) + _types[entity][1..] + "Fields";

        public string Scan(ApiEntity entity) => "scan" + _types[entity];

        public string FieldRef(ApiEntity entity, ApiField field) => $"{Fields(entity)}.{_members[entity][field.Ordinal]}";

        public string Handler(ApiEndpoint endpoint) => _handlers[endpoint];

        public IEnumerable<string> PackageNames =>
            _types.Keys.SelectMany(e => new[] { Fields(e), Scan(e) }).Concat(_handlers.Values);
    }

    private const string MainFile = """
        // Command __NAME__ serves the flows of the schema __SCHEMA__ as an HTTP API.
        //
        // Bengine generated it from the schema: change the schema and generate again
        // rather than editing this code. README.md lists its settings and endpoints.
        package main

        import (
            "context"
            "log"
            "net"
            "net/http"
            "os"
            "time"
        )

        func main() {
            var err error
            if db, err = openDB(); err != nil {
                log.Fatalf("opening the database: %v", err)
            }
            if err := initSchema(context.Background()); err != nil {
                log.Fatalf("creating the schema: %v", err)
            }

            mux := http.NewServeMux()
            routes(mux)
            addr := net.JoinHostPort(env("HOST", "127.0.0.1"), env("PORT", "8080"))
            server := &http.Server{Addr: addr, Handler: mux, ReadHeaderTimeout: 10 * time.Second}
            log.Printf("listening on http://%s", addr)
            log.Fatal(server.ListenAndServe())
        }

        // health answers that the API is up.
        func health(w http.ResponseWriter, _ *http.Request) {
            answer(w, http.StatusOK, map[string]string{"status": "ok"})
        }

        // env reads an environment variable, or the fallback when it is not set.
        func env(name, fallback string) string {
            if value := os.Getenv(name); value != "" {
                return value
            }
            return fallback
        }

        """;

    private const string SchemaFunctions = """
        // initSchema creates the schema when its first table is missing, unless DB_INIT is 0.
        func initSchema(ctx context.Context) error {
            if env("DB_INIT", "1") == "0" {
                return nil
            }
            conn, err := db.Conn(ctx)
            if err != nil {
                return err
            }
            defer conn.Close()
            if schemaExists(ctx, conn) {
                return nil
            }
            for _, statement := range schema {
                if _, err := conn.ExecContext(ctx, statement); err != nil {
                    return fmt.Errorf("%w\n%s", err, statement)
                }
            }
            return nil
        }

        // schemaExists runs the probe, which fails when the schema has not been created.
        func schemaExists(ctx context.Context, conn *sql.Conn) bool {
            rows, err := conn.QueryContext(ctx, probe)
            if err != nil {
                return false
            }
            defer rows.Close()
            for rows.Next() {
            }
            return rows.Err() == nil
        }

        """;

    private const string ValuesFile = """
        package main

        import (
            "bytes"
            "encoding/base64"
            "encoding/hex"
            "encoding/json"
            "fmt"
            "math"
            "regexp"
            "strconv"
            "strings"
            "time"
            "unicode/utf8"
        )

        // Kind is how a value travels in JSON: the contract every Bengine API keeps,
        // whatever its language.
        type Kind int

        // The kinds of values.
        const (
            KindString Kind = iota
            KindInteger
            KindDecimal
            KindFloat
            KindBoolean
            KindDate
            KindTime
            KindDateTime
            KindDateTimeOffset
            KindUUID
            KindBinary
            KindJSON
        )

        // describe says what a value of the kind looks like, for error messages.
        func (k Kind) describe() string {
            switch k {
            case KindString:
                return "a string"
            case KindInteger:
                return "an integer"
            case KindDecimal, KindFloat:
                return "a number"
            case KindBoolean:
                return "true or false"
            case KindDate:
                return "a date (YYYY-MM-DD)"
            case KindTime:
                return "a time (HH:MM:SS)"
            case KindDateTime:
                return "a timestamp (YYYY-MM-DDTHH:MM:SS)"
            case KindDateTimeOffset:
                return "a timestamp with an offset (YYYY-MM-DDTHH:MM:SS+HH:MM)"
            case KindUUID:
                return "a UUID"
            case KindBinary:
                return "base64"
            default:
                return "JSON"
            }
        }

        // Field is a column as requests read and write it. Name is its JSON key, body
        // field, and query parameter; Column is its name quoted for the database;
        // Required says a request must give it (it is NOT NULL, has no default, and
        // the database does not give it).
        type Field struct {
            Name     string
            Column   string
            Kind     Kind
            Nullable bool
            Required bool
            Rules    Rules
        }

        // Rules are the checks a validated value passes; a rule left unset does not apply.
        type Rules struct {
            MaxLength   *int
            MinLength   *int
            Pattern     *regexp.Regexp
            NotEmpty    bool
            Min         *float64
            Max         *float64
            NotNegative bool
            Earliest    *time.Time
            Latest      *time.Time
            NotFuture   bool
            NotPast     bool
        }

        // ptr gives a pointer to a copy of a value, for the rules a field sets.
        func ptr[T any](v T) *T { return &v }

        // instant reads a moment a rule is written with.
        func instant(text string) *time.Time {
            t, err := time.Parse(time.RFC3339Nano, text)
            if err != nil {
                panic(err)
            }
            return &t
        }

        // Errors says what is wrong with a request, field by field.
        type Errors map[string][]string

        // add notes a problem with a field.
        func (e Errors) add(field, message string) {
            e[field] = append(e[field], message)
        }

        // Value is a column's value, or NULL: what a request gives, a statement binds,
        // and an answer writes. Each kind has a type of its own.
        type Value interface {
            json.Marshaler
            // IsNull reports whether the value is NULL.
            IsNull() bool
        }

        const nullJSON = "null"

        // Text is a value of KindString.
        type Text struct {
            V     string
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Text) IsNull() bool { return !v.Valid }

        // MarshalJSON writes a JSON string.
        func (v Text) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return json.Marshal(v.V)
        }

        // Scan reads the database's value.
        func (v *Text) Scan(src any) error {
            *v = Text{}
            if src != nil {
                *v = Text{V: textOf(src), Valid: true}
            }
            return nil
        }

        // Integer is a value of KindInteger.
        type Integer struct {
            V     int64
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Integer) IsNull() bool { return !v.Valid }

        // MarshalJSON writes a JSON integer.
        func (v Integer) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendInt(nil, v.V, 10), nil
        }

        // Scan reads the database's value.
        func (v *Integer) Scan(src any) error {
            *v = Integer{}
            if src == nil {
                return nil
            }
            n, err := toInteger(src)
            *v = Integer{V: n, Valid: err == nil}
            return err
        }

        // Decimal is a value of KindDecimal, kept exact as its decimal text.
        type Decimal struct {
            V     string
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Decimal) IsNull() bool { return !v.Valid }

        // MarshalJSON writes a JSON number, digit for digit.
        func (v Decimal) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return []byte(v.V), nil
        }

        // Scan reads the database's value.
        func (v *Decimal) Scan(src any) error {
            *v = Decimal{}
            if src == nil {
                return nil
            }
            d, err := toDecimal(src)
            *v = Decimal{V: d, Valid: err == nil}
            return err
        }

        // Float is a value of KindFloat.
        type Float struct {
            V     float64
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Float) IsNull() bool { return !v.Valid }

        // MarshalJSON writes a JSON number.
        func (v Float) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return json.Marshal(v.V)
        }

        // Scan reads the database's value.
        func (v *Float) Scan(src any) error {
            *v = Float{}
            if src == nil {
                return nil
            }
            f, err := toFloat(src)
            *v = Float{V: f, Valid: err == nil}
            return err
        }

        // Boolean is a value of KindBoolean.
        type Boolean struct {
            V     bool
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Boolean) IsNull() bool { return !v.Valid }

        // MarshalJSON writes true or false.
        func (v Boolean) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendBool(nil, v.V), nil
        }

        // Scan reads the database's value: a number is true when it is not 0.
        func (v *Boolean) Scan(src any) error {
            *v = Boolean{}
            if src == nil {
                return nil
            }
            b, err := toBoolean(src)
            *v = Boolean{V: b, Valid: err == nil}
            return err
        }

        // Date is a value of KindDate, at midnight UTC.
        type Date struct {
            V     time.Time
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Date) IsNull() bool { return !v.Valid }

        // MarshalJSON writes "YYYY-MM-DD".
        func (v Date) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, v.V.Format(time.DateOnly)), nil
        }

        // Scan reads the database's value.
        func (v *Date) Scan(src any) error {
            *v = Date{}
            if src == nil {
                return nil
            }
            t, err := toTime(src)
            *v = Date{V: dateOf(t), Valid: err == nil}
            return err
        }

        // Time is a value of KindTime: the time since midnight.
        type Time struct {
            V     time.Duration
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Time) IsNull() bool { return !v.Valid }

        // MarshalJSON writes "HH:MM:SS", with the fraction of a second when there is one.
        func (v Time) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, clockText(v.V)), nil
        }

        // Scan reads the database's value.
        func (v *Time) Scan(src any) error {
            *v = Time{}
            if src == nil {
                return nil
            }
            d, err := toClock(src)
            *v = Time{V: d, Valid: err == nil}
            return err
        }

        // DateTime is a value of KindDateTime: a date and a clock reading without an
        // offset, kept in UTC.
        type DateTime struct {
            V     time.Time
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v DateTime) IsNull() bool { return !v.Valid }

        // MarshalJSON writes "YYYY-MM-DDTHH:MM:SS", with the fraction of a second when
        // there is one.
        func (v DateTime) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, v.V.Format("2006-01-02T15:04:05.9999999")), nil
        }

        // Scan reads the database's value, keeping its date and clock reading.
        func (v *DateTime) Scan(src any) error {
            *v = DateTime{}
            if src == nil {
                return nil
            }
            t, err := toTime(src)
            *v = DateTime{V: asUTC(t), Valid: err == nil}
            return err
        }

        // DateTimeOffset is a value of KindDateTimeOffset.
        type DateTimeOffset struct {
            V     time.Time
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v DateTimeOffset) IsNull() bool { return !v.Valid }

        // MarshalJSON writes "YYYY-MM-DDTHH:MM:SS+HH:MM", with the fraction of a second
        // when there is one.
        func (v DateTimeOffset) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, v.V.Format("2006-01-02T15:04:05.9999999-07:00")), nil
        }

        // Scan reads the database's value. A moment a driver gives in the process's
        // time zone is written in UTC.
        func (v *DateTimeOffset) Scan(src any) error {
            *v = DateTimeOffset{}
            if src == nil {
                return nil
            }
            t, err := toTime(src)
            if t.Location() == time.Local {
                t = t.UTC()
            }
            *v = DateTimeOffset{V: t, Valid: err == nil}
            return err
        }

        // UUID is a value of KindUUID.
        type UUID struct {
            V     [16]byte
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v UUID) IsNull() bool { return !v.Valid }

        // MarshalJSON writes the UUID as a string.
        func (v UUID) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, uuidText(v.V)), nil
        }

        // Scan reads the database's value: 16 bytes, or text.
        func (v *UUID) Scan(src any) error {
            *v = UUID{}
            if src == nil {
                return nil
            }
            if b, ok := src.([]byte); ok && len(b) == 16 {
                *v = UUID{V: uuidFromBytes(b), Valid: true}
                return nil
            }
            u, ok := parseUUID(textOf(src))
            if !ok {
                return fmt.Errorf("%q is not a UUID", textOf(src))
            }
            *v = UUID{V: u, Valid: true}
            return nil
        }

        // Binary is a value of KindBinary.
        type Binary struct {
            V     []byte
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v Binary) IsNull() bool { return !v.Valid }

        // MarshalJSON writes the bytes in base64.
        func (v Binary) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return strconv.AppendQuote(nil, base64.StdEncoding.EncodeToString(v.V)), nil
        }

        // Scan reads the database's value.
        func (v *Binary) Scan(src any) error {
            *v = Binary{}
            switch s := src.(type) {
            case nil:
            case []byte:
                *v = Binary{V: bytes.Clone(s), Valid: true}
            default:
                *v = Binary{V: []byte(textOf(s)), Valid: true}
            }
            return nil
        }

        // JSON is a value of KindJSON: any JSON value, stored as its text.
        type JSON struct {
            V     json.RawMessage
            Valid bool
        }

        // IsNull reports whether the value is NULL.
        func (v JSON) IsNull() bool { return !v.Valid }

        // MarshalJSON writes the value as it is.
        func (v JSON) MarshalJSON() ([]byte, error) {
            if !v.Valid {
                return []byte(nullJSON), nil
            }
            return v.V, nil
        }

        // Scan reads the database's value, which must be JSON.
        func (v *JSON) Scan(src any) error {
            *v = JSON{}
            if src == nil {
                return nil
            }
            text := []byte(textOf(src))
            if !json.Valid(text) {
                return fmt.Errorf("%q is not JSON", text)
            }
            *v = JSON{V: text, Valid: true}
            return nil
        }

        // null gives the NULL of a kind.
        func null(kind Kind) Value {
            switch kind {
            case KindInteger:
                return Integer{}
            case KindDecimal:
                return Decimal{}
            case KindFloat:
                return Float{}
            case KindBoolean:
                return Boolean{}
            case KindDate:
                return Date{}
            case KindTime:
                return Time{}
            case KindDateTime:
                return DateTime{}
            case KindDateTimeOffset:
                return DateTimeOffset{}
            case KindUUID:
                return UUID{}
            case KindBinary:
                return Binary{}
            case KindJSON:
                return JSON{}
            default:
                return Text{}
            }
        }

        // parseJSON reads a body field's JSON as a value of a kind; JSON null is NULL.
        func parseJSON(kind Kind, raw json.RawMessage) (Value, bool) {
            raw = bytes.TrimSpace(raw)
            if string(raw) == nullJSON {
                return null(kind), true
            }
            switch kind {
            case KindJSON:
                return JSON{V: bytes.Clone(raw), Valid: true}, true
            case KindInteger, KindDecimal, KindFloat:
                if len(raw) == 0 || raw[0] != '-' && (raw[0] < '0' || raw[0] > '9') {
                    return nil, false
                }
                return parseText(kind, string(raw))
            case KindBoolean:
                switch string(raw) {
                case "true":
                    return Boolean{V: true, Valid: true}, true
                case "false":
                    return Boolean{Valid: true}, true
                }
                return nil, false
            default:
                var text string
                if json.Unmarshal(raw, &text) != nil {
                    return nil, false
                }
                return parseText(kind, text)
            }
        }

        // parseText reads a route or query parameter, or a JSON string, as a value of a kind.
        func parseText(kind Kind, text string) (Value, bool) {
            switch kind {
            case KindString:
                return Text{V: text, Valid: true}, true
            case KindJSON:
                return JSON{V: json.RawMessage(text), Valid: true}, json.Valid([]byte(text))
            case KindInteger:
                n, err := strconv.ParseInt(strings.TrimSpace(text), 10, 64)
                return Integer{V: n, Valid: true}, err == nil
            case KindDecimal:
                d, ok := decimalText(text)
                return Decimal{V: d, Valid: true}, ok
            case KindFloat:
                f, err := strconv.ParseFloat(strings.TrimSpace(text), 64)
                return Float{V: f, Valid: true}, err == nil
            case KindBoolean:
                switch text {
                case "true", "1":
                    return Boolean{V: true, Valid: true}, true
                case "false", "0":
                    return Boolean{Valid: true}, true
                }
                return nil, false
            case KindDate:
                t, err := time.Parse(time.DateOnly, text)
                return Date{V: t, Valid: true}, err == nil
            case KindTime:
                d, ok := parseClock(text)
                return Time{V: d, Valid: true}, ok
            case KindDateTime:
                t, ok := parseTimestamp(text)
                return DateTime{V: asUTC(t.UTC()), Valid: true}, ok
            case KindDateTimeOffset:
                t, ok := parseTimestamp(text)
                return DateTimeOffset{V: t, Valid: true}, ok
            case KindUUID:
                u, ok := parseUUID(text)
                return UUID{V: u, Valid: true}, ok
            case KindBinary:
                b, err := base64.StdEncoding.DecodeString(text)
                return Binary{V: b, Valid: true}, err == nil
            }
            return nil, false
        }

        // check tests a validated value against its field's rules.
        func check(f *Field, v Value, errs Errors) {
            switch v := v.(type) {
            case Text:
                checkText(f, v.V, errs)
            case Integer:
                checkNumber(f, float64(v.V), errs)
            case Decimal:
                n, _ := strconv.ParseFloat(v.V, 64)
                checkNumber(f, n, errs)
            case Float:
                checkNumber(f, v.V, errs)
            case Date:
                checkMoment(f, v.V, errs)
            case DateTime:
                checkMoment(f, v.V, errs)
            case DateTimeOffset:
                checkMoment(f, v.V, errs)
            }
        }

        func checkText(f *Field, text string, errs Errors) {
            n := utf8.RuneCountInString(text)
            if f.Rules.NotEmpty && n == 0 {
                errs.add(f.Name, "cannot be empty.")
            }
            if f.Rules.MinLength != nil && n < *f.Rules.MinLength {
                errs.add(f.Name, fmt.Sprintf("is shorter than %d characters.", *f.Rules.MinLength))
            }
            if f.Rules.MaxLength != nil && n > *f.Rules.MaxLength {
                errs.add(f.Name, fmt.Sprintf("is longer than %d characters.", *f.Rules.MaxLength))
            }
            if f.Rules.Pattern != nil && !f.Rules.Pattern.MatchString(text) {
                errs.add(f.Name, "does not have the expected format.")
            }
        }

        func checkNumber(f *Field, n float64, errs Errors) {
            if f.Rules.NotNegative && n < 0 {
                errs.add(f.Name, "cannot be negative.")
            }
            if f.Rules.Min != nil && n < *f.Rules.Min {
                errs.add(f.Name, "is less than "+strconv.FormatFloat(*f.Rules.Min, 'f', -1, 64)+".")
            }
            if f.Rules.Max != nil && n > *f.Rules.Max {
                errs.add(f.Name, "is more than "+strconv.FormatFloat(*f.Rules.Max, 'f', -1, 64)+".")
            }
        }

        func checkMoment(f *Field, t time.Time, errs Errors) {
            const layout = "2006-01-02T15:04:05.0000000-07:00"
            if f.Rules.Earliest != nil && t.Before(*f.Rules.Earliest) {
                errs.add(f.Name, "is before "+f.Rules.Earliest.Format(layout)+".")
            }
            if f.Rules.Latest != nil && t.After(*f.Rules.Latest) {
                errs.add(f.Name, "is after "+f.Rules.Latest.Format(layout)+".")
            }
            if f.Rules.NotFuture && t.After(time.Now()) {
                errs.add(f.Name, "cannot be in the future.")
            }
            if f.Rules.NotPast && t.Before(time.Now().Add(-time.Minute)) {
                errs.add(f.Name, "cannot be in the past.")
            }
        }

        // textOf gives a database's value as text.
        func textOf(src any) string {
            switch s := src.(type) {
            case string:
                return s
            case []byte:
                return string(s)
            default:
                return fmt.Sprint(s)
            }
        }

        func toInteger(src any) (int64, error) {
            switch s := src.(type) {
            case int64:
                return s, nil
            case float64:
                return int64(math.Round(s)), nil
            case bool:
                if s {
                    return 1, nil
                }
                return 0, nil
            }
            text := strings.TrimSpace(textOf(src))
            if n, err := strconv.ParseInt(text, 10, 64); err == nil {
                return n, nil
            }
            f, err := strconv.ParseFloat(text, 64)
            if err != nil {
                return 0, fmt.Errorf("%q is not an integer", text)
            }
            return int64(math.Round(f)), nil
        }

        func toDecimal(src any) (string, error) {
            switch s := src.(type) {
            case int64:
                return strconv.FormatInt(s, 10), nil
            case float64:
                if math.IsNaN(s) || math.IsInf(s, 0) {
                    return "", fmt.Errorf("%v is not a decimal", s)
                }
                return strconv.FormatFloat(s, 'f', -1, 64), nil
            }
            text, ok := decimalText(textOf(src))
            if !ok {
                return "", fmt.Errorf("%q is not a decimal", textOf(src))
            }
            return text, nil
        }

        func toFloat(src any) (float64, error) {
            switch s := src.(type) {
            case float64:
                return s, nil
            case int64:
                return float64(s), nil
            }
            return strconv.ParseFloat(strings.TrimSpace(textOf(src)), 64)
        }

        func toBoolean(src any) (bool, error) {
            switch s := src.(type) {
            case bool:
                return s, nil
            case int64:
                return s != 0, nil
            case float64:
                return s != 0, nil
            }
            switch text := strings.ToLower(strings.TrimSpace(textOf(src))); text {
            case "1", "true", "t":
                return true, nil
            case "0", "false", "f":
                return false, nil
            default:
                return false, fmt.Errorf("%q is not true or false", text)
            }
        }

        func toTime(src any) (time.Time, error) {
            if t, ok := src.(time.Time); ok {
                return t, nil
            }
            t, ok := parseTimestamp(textOf(src))
            if !ok {
                return t, fmt.Errorf("%q is not a timestamp", textOf(src))
            }
            return t, nil
        }

        func toClock(src any) (time.Duration, error) {
            if t, ok := src.(time.Time); ok {
                return sinceMidnight(t), nil
            }
            d, ok := parseClock(textOf(src))
            if !ok {
                return 0, fmt.Errorf("%q is not a time of day", textOf(src))
            }
            return d, nil
        }

        // decimalText writes a decimal number in plain notation ("1.5e2" is "150"),
        // keeping the digits it has after the point; ok is false when the text is not
        // a number.
        func decimalText(text string) (string, bool) {
            text = strings.TrimSpace(text)
            sign := ""
            if text != "" && (text[0] == '-' || text[0] == '+') {
                if text[0] == '-' {
                    sign = "-"
                }
                text = text[1:]
            }
            exponent := 0
            if i := strings.IndexAny(text, "eE"); i >= 0 {
                e, err := strconv.Atoi(text[i+1:])
                if err != nil || e < -1000 || e > 1000 {
                    return "", false
                }
                text, exponent = text[:i], e
            }
            whole, fraction, _ := strings.Cut(text, ".")
            if whole+fraction == "" || strings.Trim(whole+fraction, "0123456789") != "" {
                return "", false
            }
            if exponent != 0 {
                digits, point := whole+fraction, len(whole)+exponent
                if point < 0 {
                    digits, point = strings.Repeat("0", -point)+digits, 0
                }
                if point > len(digits) {
                    digits += strings.Repeat("0", point-len(digits))
                }
                whole, fraction = digits[:point], strings.TrimRight(digits[point:], "0")
            }
            whole = strings.TrimLeft(whole, "0")
            if whole == "" {
                whole = "0"
            }
            if strings.Trim(whole+fraction, "0") == "" {
                sign = ""
            }
            if fraction == "" {
                return sign + whole, true
            }
            return sign + whole + "." + fraction, true
        }

        // timestampLayouts are the forms a timestamp is read in: ISO 8601 with a T or a
        // space, with or without seconds (and their fraction) and an offset, or a date.
        var timestampLayouts = []string{
            "2006-01-02T15:04:05Z07:00",
            "2006-01-02T15:04:05",
            "2006-01-02 15:04:05Z07:00",
            "2006-01-02 15:04:05",
            "2006-01-02T15:04Z07:00",
            "2006-01-02T15:04",
            "2006-01-02 15:04",
            time.DateOnly,
        }

        // parseTimestamp reads a timestamp; one without an offset is in UTC.
        func parseTimestamp(text string) (time.Time, bool) {
            text = strings.TrimSpace(text)
            for _, layout := range timestampLayouts {
                if t, err := time.Parse(layout, text); err == nil {
                    return t, true
                }
            }
            return time.Time{}, false
        }

        // parseClock reads a time of day, HH:MM or HH:MM:SS with a fraction or not,
        // after a day count of 0 or none ("+00 10:30:00.000000" is how Oracle writes an
        // interval).
        func parseClock(text string) (time.Duration, bool) {
            text = strings.TrimSpace(text)
            if days, clock, found := strings.Cut(text, " "); found {
                if n, err := strconv.Atoi(days); err != nil || n != 0 {
                    return 0, false
                }
                text = clock
            }
            for _, layout := range []string{"15:04:05", "15:04"} {
                if t, err := time.Parse(layout, text); err == nil {
                    return sinceMidnight(t), true
                }
            }
            return 0, false
        }

        // parseUUID reads a UUID: 32 hex digits, grouped 8-4-4-4-12 or not, in braces or not.
        func parseUUID(text string) ([16]byte, bool) {
            var u [16]byte
            text = strings.TrimSpace(text)
            if len(text) == 38 && (text[0] == '{' && text[37] == '}' || text[0] == '(' && text[37] == ')') {
                text = text[1:37]
            }
            if len(text) == 36 {
                if text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-' {
                    return u, false
                }
                text = text[:8] + text[9:13] + text[14:18] + text[19:23] + text[24:]
            }
            if len(text) != 32 {
                return u, false
            }
            _, err := hex.Decode(u[:], []byte(text))
            return u, err == nil
        }

        // uuidText writes a UUID in lower case, grouped 8-4-4-4-12.
        func uuidText(u [16]byte) string {
            h := hex.EncodeToString(u[:])
            return h[:8] + "-" + h[8:12] + "-" + h[12:16] + "-" + h[16:20] + "-" + h[20:]
        }

        // clockText writes a time of day: HH:MM:SS, with the fraction of a second when
        // there is one.
        func clockText(d time.Duration) string {
            return time.Time{}.Add(d).Format("15:04:05.9999999")
        }

        func sinceMidnight(t time.Time) time.Duration {
            return time.Duration(t.Hour())*time.Hour + time.Duration(t.Minute())*time.Minute +
                time.Duration(t.Second())*time.Second + time.Duration(t.Nanosecond())
        }

        // asUTC keeps a moment's date and clock reading, in UTC.
        func asUTC(t time.Time) time.Time {
            return time.Date(t.Year(), t.Month(), t.Day(), t.Hour(), t.Minute(), t.Second(), t.Nanosecond(), time.UTC)
        }

        // dateOf keeps a moment's date, at midnight UTC.
        func dateOf(t time.Time) time.Time {
            return time.Date(t.Year(), t.Month(), t.Day(), 0, 0, 0, 0, time.UTC)
        }

        """;

    private const string HttpFile = """
        package main

        import (
            "encoding/json"
            "errors"
            "fmt"
            "io"
            "log"
            "net/http"
            "slices"
            "strconv"
            "strings"
        )

        // maxPageSize is the most rows a list's page holds.
        const maxPageSize = 1000

        // handle runs an endpoint's handler. An error it returns is the database's: the
        // answer is 409 when the database refused a change for a constraint (a
        // duplicate, a missing reference, a NULL), and 500 otherwise.
        func handle(h func(http.ResponseWriter, *http.Request) error) http.HandlerFunc {
            return func(w http.ResponseWriter, r *http.Request) {
                err := h(w, r)
                if err == nil {
                    return
                }
                status := http.StatusInternalServerError
                if isConflict(err) {
                    status = http.StatusConflict
                } else {
                    log.Printf("%s %s: %v", r.Method, r.URL.Path, err)
                }
                answer(w, status, failure{Error: err.Error()})
            }
        }

        // failure is the answer to a request that failed.
        type failure struct {
            Error string `json:"error"`
        }

        // invalid is the answer to a request whose values are not valid.
        type invalid struct {
            Error  string `json:"error"`
            Errors Errors `json:"errors"`
        }

        // answer writes a value as JSON with a status; 204, or no value, has no body.
        func answer(w http.ResponseWriter, status int, value any) error {
            if status == http.StatusNoContent || value == nil {
                w.WriteHeader(status)
                return nil
            }
            data, err := json.Marshal(value)
            if err != nil {
                return err
            }
            w.Header().Set("Content-Type", "application/json; charset=utf-8")
            w.WriteHeader(status)
            w.Write(data)
            return nil
        }

        // notFound answers 404.
        func notFound(w http.ResponseWriter) error {
            return answer(w, http.StatusNotFound, failure{Error: "Not found."})
        }

        // bad answers 400, saying what is wrong.
        func bad(w http.ResponseWriter, message string) error {
            return answer(w, http.StatusBadRequest, failure{Error: message})
        }

        // answer answers 400 with the errors, field by field.
        func (e Errors) answer(w http.ResponseWriter) error {
            return answer(w, http.StatusBadRequest, invalid{Error: "The request is not valid.", Errors: e})
        }

        // readBody reads the request's body, which must be a JSON object, or says what
        // is wrong with it.
        func readBody(r *http.Request) (map[string]json.RawMessage, string) {
            data, err := io.ReadAll(r.Body)
            if err != nil {
                return nil, "The body could not be read."
            }
            var body map[string]json.RawMessage
            if err := json.Unmarshal(data, &body); err != nil {
                var notObject *json.UnmarshalTypeError
                if errors.As(err, &notObject) {
                    return nil, "The body is a JSON object."
                }
                return nil, "The body is not JSON."
            }
            if body == nil {
                return nil, "The body is a JSON object."
            }
            return body, ""
        }

        // routeValue reads a route parameter as the field's kind.
        func routeValue(r *http.Request, name string, f *Field, errs Errors) Value {
            return textValue(r.PathValue(name), true, name, f, errs)
        }

        // queryValue reads a query parameter as the field's kind.
        func queryValue(r *http.Request, name string, f *Field, errs Errors) Value {
            text, ok := query(r, name)
            return textValue(text, ok, name, f, errs)
        }

        func textValue(text string, present bool, name string, f *Field, errs Errors) Value {
            if !present {
                errs.add(name, "is required.")
                return null(f.Kind)
            }
            v, ok := parseText(f.Kind, text)
            if !ok {
                errs.add(name, "must be "+f.Kind.describe()+".")
                return null(f.Kind)
            }
            return v
        }

        // bodyValue reads one body field as the field's kind.
        func bodyValue(body map[string]json.RawMessage, name string, f *Field, errs Errors) Value {
            raw, ok := body[name]
            if !ok {
                errs.add(name, "is required.")
                return null(f.Kind)
            }
            v, ok := parseJSON(f.Kind, raw)
            if !ok {
                errs.add(name, "must be "+f.Kind.describe()+".")
                return null(f.Kind)
            }
            return v
        }

        // bodyValues reads the body fields a step writes (those the body has) and checks
        // the validated ones: present when required, and within their rules.
        func bodyValues(body map[string]json.RawMessage, written, validated []*Field, errs Errors) []fieldValue {
            fields := slices.Clone(written)
            for _, f := range validated {
                if !slices.Contains(fields, f) {
                    fields = append(fields, f)
                }
            }
            var values []fieldValue
            for _, f := range fields {
                checked, writes := slices.Contains(validated, f), slices.Contains(written, f)
                raw, ok := body[f.Name]
                if !ok {
                    if checked && f.Required {
                        errs.add(f.Name, "is required.")
                    }
                    continue
                }
                v, ok := parseJSON(f.Kind, raw)
                switch {
                case !ok:
                    errs.add(f.Name, "must be "+f.Kind.describe()+".")
                case v.IsNull() && !f.Nullable:
                    errs.add(f.Name, "cannot be null.")
                default:
                    if checked && !v.IsNull() {
                        check(f, v, errs)
                    }
                    if writes {
                        values = append(values, fieldValue{f, v})
                    }
                }
            }
            return values
        }

        // query gets a query parameter, its name matched without regard to case.
        func query(r *http.Request, name string) (string, bool) {
            values := r.URL.Query()
            if v, ok := values[name]; ok {
                return strings.Join(v, ","), true
            }
            for key, v := range values {
                if strings.EqualFold(key, name) {
                    return strings.Join(v, ","), true
                }
            }
            return "", false
        }

        // wholeNumber reads a whole-number query parameter from 1 to limit.
        func wholeNumber(r *http.Request, name string, fallback, limit int, errs Errors) int {
            text, ok := query(r, name)
            if !ok {
                return fallback
            }
            if n, err := strconv.Atoi(strings.TrimSpace(text)); err == nil && n >= 1 && n <= limit {
                return n
            }
            errs.add(name, fmt.Sprintf("must be a whole number from 1 to %d.", limit))
            return fallback
        }

        // order reads ?sort=column (or -column) into an ORDER BY list that ends with the
        // default order, so pages are stable.
        func order(r *http.Request, sorts []*Field, fallback string, errs Errors) string {
            text, _ := query(r, "sort")
            if text == "" {
                return fallback
            }
            name := strings.TrimLeft(text, "-")
            i := slices.IndexFunc(sorts, func(f *Field) bool { return f.Name == name })
            if i < 0 {
                if len(sorts) == 0 {
                    errs.add("sort", "is not available.")
                } else {
                    names := make([]string, len(sorts))
                    for j, f := range sorts {
                        names[j] = f.Name
                    }
                    errs.add("sort", "can be one of: "+strings.Join(names, ", ")+".")
                }
                return fallback
            }
            direction := " ASC"
            if strings.HasPrefix(text, "-") {
                direction = " DESC"
            }
            columns := []string{sorts[i].Column + direction}
            for _, column := range strings.Split(fallback, ", ") {
                if column != sorts[i].Column {
                    columns = append(columns, column)
                }
            }
            return strings.Join(columns, ", ")
        }

        """;

    private const string StatementsFile = """
        package main

        import (
            "bytes"
            "context"
            "database/sql"
            "encoding/json"
            "math"
            "net/http"
            "strings"
        )

        // querier runs statements: the pool, or one of its connections.
        type querier interface {
            ExecContext(ctx context.Context, query string, args ...any) (sql.Result, error)
            QueryContext(ctx context.Context, query string, args ...any) (*sql.Rows, error)
        }

        // exec runs a statement and gives the number of rows it changed.
        func exec(ctx context.Context, q querier, statement string, params ...any) (int64, error) {
            result, err := q.ExecContext(ctx, statement, params...)
            if err != nil {
                return 0, err
            }
            return result.RowsAffected()
        }

        // queryRows runs a query and reads at most limit of its rows with scan.
        func queryRows[T any](ctx context.Context, q querier, scan func(*sql.Rows) (T, error), limit int, statement string, params ...any) ([]T, error) {
            rows, err := q.QueryContext(ctx, statement, params...)
            if err != nil {
                return nil, err
            }
            defer rows.Close()
            items := []T{}
            for len(items) < limit && rows.Next() {
                item, err := scan(rows)
                if err != nil {
                    return nil, err
                }
                items = append(items, item)
            }
            return items, rows.Err()
        }

        // queryRow runs a query and reads its first row; found is false when it has none.
        func queryRow[T any](ctx context.Context, q querier, scan func(*sql.Rows) (T, error), statement string, params ...any) (row T, found bool, err error) {
            items, err := queryRows(ctx, q, scan, 1, statement, params...)
            if err != nil || len(items) == 0 {
                return row, false, err
            }
            return items[0], true, nil
        }

        // fieldValue is the value a request gives a field.
        type fieldValue struct {
            field *Field
            value Value
        }

        // valuesOf gives the values alone, in order.
        func valuesOf(values []fieldValue) []Value {
            list := make([]Value, len(values))
            for i, v := range values {
                list[i] = v.value
            }
            return list
        }

        // valueOf gives the value of a field among values, or NULL when it has none.
        func valueOf(values []fieldValue, f *Field) Value {
            for _, v := range values {
                if v.field == f {
                    return v.value
                }
            }
            return null(f.Kind)
        }

        // object writes values as a JSON object, keyed by their fields' names in order:
        // what an insert answers when it cannot read its row back.
        type object []fieldValue

        // MarshalJSON writes the object.
        func (o object) MarshalJSON() ([]byte, error) {
            var b bytes.Buffer
            b.WriteByte('{')
            for i, v := range o {
                if i > 0 {
                    b.WriteByte(',')
                }
                key, err := json.Marshal(v.field.Name)
                if err != nil {
                    return nil, err
                }
                value, err := v.value.MarshalJSON()
                if err != nil {
                    return nil, err
                }
                b.Write(key)
                b.WriteByte(':')
                b.Write(value)
            }
            b.WriteByte('}')
            return b.Bytes(), nil
        }

        // insert is how an insert writes its row. The column list is built from the
        // fields the body has, so a field it lacks keeps its default.
        type insert struct {
            into      string // INSERT INTO table
            output    string // what goes between the column list and VALUES
            empty     string // what follows into (and output) when the body has no fields
            returning string // what ends the statement
        }

        // statement builds the INSERT of the values, with its arguments.
        func (s insert) statement(values []fieldValue) (string, []any) {
            if len(values) == 0 {
                return s.into + s.output + s.empty + s.returning, nil
            }
            columns := make([]string, len(values))
            marks := make([]string, len(values))
            for i, v := range values {
                columns[i] = v.field.Column
                marks[i] = placeholder(i)
            }
            statement := s.into + " (" + strings.Join(columns, ", ") + ")" + s.output +
                " VALUES (" + strings.Join(marks, ", ") + ")" + s.returning
            return statement, args(valuesOf(values)...)
        }

        // update builds an UPDATE that sets the values on the rows the match finds,
        // with its arguments.
        func update(prefix string, values []fieldValue, match ...fieldValue) (string, []any) {
            set := make([]string, len(values))
            for i, v := range values {
                set[i] = v.field.Column + " = " + placeholder(i)
            }
            where := make([]string, len(match))
            for i, v := range match {
                where[i] = v.field.Column + " = " + placeholder(len(values)+i)
            }
            statement := prefix + strings.Join(set, ", ") + " WHERE " + strings.Join(where, " AND ")
            return statement, args(append(valuesOf(values), valuesOf(match)...)...)
        }

        // listing is how a list pages, filters, and sorts.
        type listing struct {
            query    string   // SELECT … FROM …
            filters  []*Field // the columns the query string may filter on, by equality
            sorts    []*Field // the columns ?sort= may name
            order    string   // the order when the request gives none
            pageSize int      // the page size when the request gives none
        }

        // page is a list request read: the page it asks for, and the query that reads
        // it with one row more, which says whether there are more.
        type page struct {
            page, size int
            query      string
            args       []any
        }

        // read reads a list request: page, pageSize, sort, and the filters.
        func (l listing) read(r *http.Request, errs Errors) page {
            number := wholeNumber(r, "page", 1, math.MaxInt32, errs)
            size := wholeNumber(r, "pageSize", l.pageSize, maxPageSize, errs)
            var where []string
            var values []Value
            for _, f := range l.filters {
                if _, ok := query(r, f.Name); ok {
                    where = append(where, f.Column+" = "+placeholder(len(values)))
                    values = append(values, queryValue(r, f.Name, f, errs))
                }
            }
            statement := l.query
            if len(where) > 0 {
                statement += " WHERE " + strings.Join(where, " AND ")
            }
            statement += " ORDER BY " + order(r, l.sorts, l.order, errs) + pageClause(int64(size)+1, int64(number-1)*int64(size))
            return page{page: number, size: size, query: statement, args: args(values...)}
        }

        // pageOf is the answer of a list.
        type pageOf[T any] struct {
            Items    []T  `json:"items"`
            Page     int  `json:"page"`
            PageSize int  `json:"pageSize"`
            HasMore  bool `json:"hasMore"`
        }

        // newPage answers a page from the rows read for it: the row past its size only
        // says there are more.
        func newPage[T any](items []T, number, size int) pageOf[T] {
            more := len(items) > size
            if more {
                items = items[:size]
            }
            return pageOf[T]{Items: items, Page: number, PageSize: size, HasMore: more}
        }

        """;
}
