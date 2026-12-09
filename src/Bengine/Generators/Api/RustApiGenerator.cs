namespace Bengine.Generators.Api;

using System.Globalization;
using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Flows;
using Bengine.Models.Flows;
using Bengine.Validation;

/// <summary>
/// Generates a Rust API on axum (0.8) and tokio that runs a schema's flows through
/// sqlx (0.8), built with only the sqlx driver of the database it talks to. sqlx
/// has no SQL Server or Oracle driver, so those databases are not supported.
/// </summary>
/// <remarks>
/// The code is laid out as <c>cargo fmt</c> lays it out with its default widths,
/// so a generated project is rustfmt-clean as it is.
/// </remarks>
public sealed class RustApiGenerator : ApiGeneratorBase
{
    // rustfmt's defaults: max_width, and fn_call_width / array_width (the arguments or
    // items of one line); a chain stays on one line while it is narrower than chain_width.
    private const int MaxWidth = 100;
    private const int ListWidth = 60;
    private const int ChainWidth = 60;

    private static readonly HashSet<string> Keywords =
    [
        "as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum", "extern", "false", "fn", "for",
        "gen", "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self", "static",
        "struct", "super", "trait", "true", "try", "type", "unsafe", "use", "where", "while", "abstract", "become", "box",
        "do", "final", "macro", "override", "priv", "typeof", "unsized", "virtual", "yield", "union",
    ];

    /// <inheritdoc />
    public override Language Language => Language.Rust;

    /// <inheritdoc />
    public override ApiFramework Framework => ApiFramework.Axum;

    /// <inheritdoc />
    public override string Tool => "cargo";

    /// <inheritdoc />
    public override IReadOnlyList<DatabaseProvider> Providers { get; } =
        [DatabaseProvider.PostgreSql, DatabaseProvider.MySql, DatabaseProvider.Sqlite];

    /// <inheritdoc />
    protected override PlaceholderStyle PlaceholdersFor(DatabaseProvider provider) =>
        provider == DatabaseProvider.PostgreSql ? PlaceholderStyle.Dollar : PlaceholderStyle.Question;

    /// <inheritdoc />
    protected override IReadOnlyList<ProjectCommand> Setup(ApiPlan plan, string name) =>
        [new ProjectCommand { Program = "cargo", Arguments = ["build"] }];

    /// <inheritdoc />
    protected override ProjectCommand Start(ApiPlan plan, string name) => new() { Program = $"target/debug/{name}" };

    /// <inheritdoc />
    protected override IEnumerable<ProjectFile> Render(ApiPlan plan, string name)
    {
        var names = new RustNames(plan);
        yield return File("Cargo.toml", CargoToml(plan, name));
        yield return File(".gitignore", "/target\n");
        yield return File("src/main.rs", MainFile.Replace("__CRATE__", name.Replace('-', '_'), StringComparison.Ordinal));
        yield return File("src/lib.rs", LibFile.Replace("__SCHEMA__", Doc(plan.Name), StringComparison.Ordinal));
        yield return File("src/values.rs", ValuesFile);
        yield return File("src/http.rs", HttpFile);
        yield return File("src/steps.rs", StepsFile.Replace("__MAX_PAGE_SIZE__", Number(FlowValidator.MaxPageSize), StringComparison.Ordinal));
        yield return File("src/db.rs", Db(plan));
        yield return File("src/models.rs", Models(plan, names));
        yield return File("src/endpoints.rs", Endpoints(plan, names));
    }

    private static ProjectFile File(string path, string content) => new() { Path = path, Content = content };

    private static string CargoToml(ApiPlan plan, string name)
    {
        var sqlx = plan.Provider switch
        {
            DatabaseProvider.PostgreSql => "\"postgres\", \"chrono\", \"uuid\", \"rust_decimal\", \"json\"",
            DatabaseProvider.MySql => "\"mysql\", \"chrono\", \"rust_decimal\"",
            _ => "\"sqlite\"",
        };

        return $$"""
            [package]
            name = "{{name}}"
            version = "0.1.0"
            edition = "2024"
            publish = false

            [dependencies]
            axum = "0.8"
            base64 = "0.22"
            chrono = { version = "0.4", default-features = false, features = ["clock", "serde", "std"] }
            regex = "1"
            rust_decimal = { version = "1", features = ["serde-float", "serde-arbitrary-precision"] }
            serde = { version = "1", features = ["derive"] }
            serde_json = { version = "1", features = ["arbitrary_precision", "preserve_order"] }
            sqlx = { version = "0.8", default-features = false, features = ["runtime-tokio", {{sqlx}}] }
            tokio = { version = "1", features = ["macros", "net", "rt-multi-thread"] }
            uuid = { version = "1", features = ["serde"] }

            """;
    }

    private static string Db(ApiPlan plan)
    {
        var (head, pool, bind, columns) = plan.Provider switch
        {
            DatabaseProvider.PostgreSql => (PostgresHead, PostgresPool, PostgresBind, PostgresColumns),
            DatabaseProvider.MySql => (MySqlHead, MySqlPool, MySqlBind, MySqlColumns),
            DatabaseProvider.Sqlite => (SqliteHead, SqlitePool, SqliteBind, SqliteColumns),
            _ => throw new NotSupportedException($"The Rust API does not support {plan.Provider}."),
        };

        var text = new StringBuilder(head).AppendLine();
        text.AppendLine("/// The statements that create the schema, in order.");
        Array(text, string.Empty, "const SCHEMA: &[&str] = &[", "];", [.. plan.SchemaStatements.Select(Lit)]);
        text.AppendLine();
        text.AppendLine("/// A query that fails while the schema has not been created.");
        Constant(text, "PROBE", Lit(plan.SchemaProbe));
        text.AppendLine();
        text.Append(pool).AppendLine();
        text.Append(DbInitialize).AppendLine();
        text.AppendLine("/// Writes the placeholder of the parameter at an index.");
        text.AppendLine(plan.Placeholders == PlaceholderStyle.Dollar
            ? "pub fn placeholder(index: usize) -> String {\n    format!(\"${}\", index + 1)\n}"
            : "pub fn placeholder(_index: usize) -> String {\n    \"?\".to_owned()\n}");
        text.AppendLine();
        text.AppendLine("/// Limits a query to a page.");
        text.AppendLine("pub fn page(limit: i64, offset: i64) -> String {");
        text.AppendLine(plan.Paging == ApiPaging.OffsetFetch
            ? "    format!(\" OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY\")"
            : "    format!(\" LIMIT {limit} OFFSET {offset}\")");
        text.AppendLine("}").AppendLine();
        text.Append(DbQuery).AppendLine();
        text.Append(bind).AppendLine();
        text.Append(DbColumns).AppendLine();
        text.Append(columns).AppendLine();
        text.Append(DbHelpers);
        return text.ToString();
    }

    private static string Models(ApiPlan plan, RustNames names)
    {
        var kinds = plan.Entities.SelectMany(e => e.Fields).Select(f => f.Kind).ToHashSet();
        var chrono = new List<string>();
        if (kinds.Contains(ApiValueKind.DateTimeOffset))
        {
            chrono.AddRange(["DateTime", "FixedOffset"]);
        }

        chrono.AddRange(new (ApiValueKind Kind, string Name)[]
            {
                (ApiValueKind.Date, "NaiveDate"),
                (ApiValueKind.DateTime, "NaiveDateTime"),
                (ApiValueKind.Time, "NaiveTime"),
            }
            .Where(t => kinds.Contains(t.Kind))
            .Select(t => t.Name));

        var text = new StringBuilder();
        text.AppendLine("//! The tables the endpoints use: a record per row, read by position, and the");
        text.AppendLine("//! columns as requests read and write them.").AppendLine();
        if (chrono.Count > 0)
        {
            text.AppendLine(chrono.Count == 1 ? $"use chrono::{chrono[0]};" : $"use chrono::{{{string.Join(", ", chrono)}}};");
        }

        if (kinds.Contains(ApiValueKind.Decimal))
        {
            text.AppendLine("use rust_decimal::Decimal;");
        }

        text.AppendLine("use serde::Serialize;");
        if (kinds.Contains(ApiValueKind.Uuid))
        {
            text.AppendLine("use uuid::Uuid;");
        }

        text.AppendLine();
        text.AppendLine("use crate::db::{self, DbRow};");
        text.AppendLine(kinds.Contains(ApiValueKind.Binary) ? "use crate::values::{Binary, Field, Kind};" : "use crate::values::{Field, Kind};");

        foreach (var entity in plan.Entities)
        {
            var type = names.Type(entity);
            text.AppendLine();
            text.AppendLine($"/// A row of `{Doc(entity.Table.Name)}`.");
            text.AppendLine("#[derive(Debug, Serialize)]");
            text.AppendLine($"pub struct {type} {{");
            foreach (var field in entity.Fields)
            {
                if (names.Member(field) != field.Name)
                {
                    text.AppendLine($"    #[serde(rename = {Lit(field.Name)})]");
                }

                text.AppendLine($"    pub {names.Member(field)}: {RustType(field)},");
            }

            text.AppendLine("}").AppendLine();
            text.AppendLine($"impl {type} {{");
            foreach (var field in entity.Fields)
            {
                FieldDefinition(text, field, names);
                text.AppendLine();
            }

            text.AppendLine("    /// Reads a row selected in column order.");
            text.AppendLine("    pub fn from_row(row: DbRow) -> Result<Self, sqlx::Error> {");
            text.AppendLine("        Ok(Self {");
            foreach (var field in entity.Fields)
            {
                var read = field.Nullable ? "db::nullable" : "db::column";
                text.AppendLine($"            {names.Member(field)}: {read}(&row, {Number(field.Ordinal)})?,");
            }

            text.AppendLine("        })");
            text.AppendLine("    }");
            text.AppendLine("}");
        }

        return text.ToString();
    }

    private static void FieldDefinition(StringBuilder text, ApiField field, RustNames names)
    {
        text.AppendLine($"    pub const {names.Constant(field)}: Field = Field {{");
        text.AppendLine($"        name: {Lit(field.Name)},");
        text.AppendLine($"        column: {Lit(field.Quoted)},");
        text.AppendLine($"        kind: Kind::{field.Kind},");
        text.AppendLine($"        nullable: {Bool(field.Nullable)},");
        text.AppendLine($"        required: {Bool(field.Required)},");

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
            text.AppendLine($"        max_length: Some({Number(max)}),");
        }

        if (validation.String is { } rules)
        {
            if (rules.MinLength is { } min)
            {
                text.AppendLine($"        min_length: Some({Number(min)}),");
            }

            if (rules.Pattern is { } pattern)
            {
                Some(text, "pattern", Lit(pattern));
            }

            if (!rules.AllowEmpty)
            {
                text.AppendLine("        allow_empty: false,");
            }
        }

        if (validation.Numeric is { } numeric)
        {
            if (numeric.MinValue is { } least)
            {
                text.AppendLine($"        min: Some({Float(least)}),");
            }

            if (numeric.MaxValue is { } most)
            {
                text.AppendLine($"        max: Some({Float(most)}),");
            }

            if (!numeric.AllowNegative)
            {
                text.AppendLine("        allow_negative: false,");
            }
        }

        if (validation.Date is { } date)
        {
            if (date.MinValue is { } earliest)
            {
                Some(text, "earliest", Lit(Moment(earliest)));
            }

            if (date.MaxValue is { } latest)
            {
                Some(text, "latest", Lit(Moment(latest)));
            }

            if (!date.AllowFuture)
            {
                text.AppendLine("        allow_future: false,");
            }

            if (!date.AllowPast)
            {
                text.AppendLine("        allow_past: false,");
            }
        }

        text.AppendLine("        ..Field::DEFAULT");
        text.AppendLine("    };");
    }

    private static string Endpoints(ApiPlan plan, RustNames names)
    {
        var endpoints = plan.Endpoints;
        bool Any(Func<ApiEndpoint, bool> test) => endpoints.Any(test);
        bool From(ApiEndpoint e, FlowValueSource source) => e.Inputs.Any(i => i.Value.Source == source);
        var bodies = Any(e => e.Kind is FlowStepKind.Insert or FlowStepKind.Update || From(e, FlowValueSource.Body));
        var routes = Any(e => From(e, FlowValueSource.Route));
        var queries = Any(e => e.Kind == FlowStepKind.List || From(e, FlowValueSource.Query));
        var echoes = Any(e => e.Insert is { Mode: not ApiInsertMode.Returning });

        var text = new StringBuilder();
        text.AppendLine("//! The schema's flows, one endpoint each.").AppendLine();
        text.AppendLine("use axum::Router;");
        if (bodies)
        {
            text.AppendLine("use axum::body::Bytes;");
        }

        text.AppendLine($"use axum::extract::{Braced([.. new[] { routes ? "Path" : null, queries ? "Query" : null, "State" }.OfType<string>()])};");
        text.AppendLine("use axum::response::Response;");
        var methods = endpoints.Select(e => Method(e.Method)).Append("get").Distinct().Order(StringComparer.Ordinal).ToList();
        text.AppendLine($"use axum::routing::{Braced(methods)};");
        text.AppendLine("use serde_json::json;").AppendLine();
        text.AppendLine("use crate::db::{self, Pool};");
        var http = new List<string>();
        if (echoes)
        {
            http.Add("Echo");
        }

        if (Any(e => e.Inputs.Count > 0 || e.Kind is FlowStepKind.Insert or FlowStepKind.Update))
        {
            http.Add("Errors");
        }

        http.Add("Problem");
        if (queries)
        {
            http.Add("QueryValues");
        }

        if (routes)
        {
            http.Add("RouteValues");
        }

        text.AppendLine($"use crate::http::{Braced(["self", .. http])};");
        var types = plan.Entities.Select(names.Type).Order(StringComparer.Ordinal).ToList();
        text.AppendLine($"use crate::models::{Braced(types)};");
        var steps = new (bool Used, string Name)[]
        {
            (Any(e => e.Kind is FlowStepKind.Insert or FlowStepKind.Update), "Body"),
            (Any(e => e.Kind == FlowStepKind.Insert), "Insert"),
            (Any(e => e.Kind == FlowStepKind.List), "List"),
            (Any(e => e.Kind == FlowStepKind.List), "Page"),
            (Any(e => e.Kind == FlowStepKind.Update), "Update"),
        };
        if (steps.Any(s => s.Used))
        {
            text.AppendLine($"use crate::steps::{Braced([.. steps.Where(s => s.Used).Select(s => s.Name)])};");
        }

        // axum takes one route per path; endpoints whose routes differ only in their
        // parameters' names share the first one's path and read their parameters by position.
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        text.AppendLine();
        text.AppendLine("/// Maps the endpoints.");
        text.AppendLine("pub fn router() -> Router<Pool> {");
        text.AppendLine("    Router::new()");
        text.AppendLine("        .route(\"/health\", get(health))");
        foreach (var endpoint in endpoints)
        {
            var path = paths.TryAdd(Shape(endpoint.Route), endpoint.Route) ? endpoint.Route : paths[Shape(endpoint.Route)];
            var arguments = new[] { Lit(path), $"{Method(endpoint.Method)}({names.Handler(endpoint)})" };
            Call(text, "        ", ".route", arguments, string.Empty);
        }

        text.AppendLine("}").AppendLine();
        text.AppendLine("/// GET /health");
        text.AppendLine("async fn health() -> Response {");
        text.AppendLine("    http::answer(200, &json!({ \"status\": \"ok\" }))");
        text.AppendLine("}");
        foreach (var endpoint in endpoints)
        {
            text.AppendLine();
            Handler(text, endpoint, names);
        }

        return text.ToString();
    }

    private static void Handler(StringBuilder text, ApiEndpoint endpoint, RustNames names)
    {
        var handler = names.Handler(endpoint);
        var type = names.Type(endpoint.Entity);
        var constant = names.Constant(endpoint, string.Empty);
        var body = names.Constant(endpoint, "_BODY");
        var find = names.Constant(endpoint, "_FIND");

        switch (endpoint.Kind)
        {
            case FlowStepKind.List:
                var list = endpoint.List!;
                text.AppendLine($"const {constant}: List = List {{");
                text.AppendLine($"    select: {Lit(list.Select)},");
                Array(text, "    ", "filters: &[", "],", [.. list.Filters.Select(names.Reference)]);
                Array(text, "    ", "sorts: &[", "],", [.. list.Sorts.Select(names.Reference)]);
                text.AppendLine($"    order: {Lit(list.DefaultOrder)},");
                text.AppendLine($"    page_size: {Number(list.PageSize)},");
                text.AppendLine("};").AppendLine();
                break;

            case FlowStepKind.Find:
                Constant(text, constant, Lit(endpoint.Find!.Sql));
                text.AppendLine();
                break;

            case FlowStepKind.Delete:
                Constant(text, constant, Lit(endpoint.Delete!.Sql));
                text.AppendLine();
                break;

            case FlowStepKind.Insert:
                var insert = endpoint.Insert!;
                if (insert.Mode == ApiInsertMode.ReturningInto)
                {
                    throw new NotSupportedException("The Rust API has no insert that returns its key into a parameter.");
                }

                BodyDefinition(text, body, endpoint, names);
                text.AppendLine($"const {constant}: Insert = Insert {{");
                text.AppendLine($"    into: {Lit(insert.Into)},");
                text.AppendLine($"    output: {Lit(insert.Output)},");
                text.AppendLine($"    empty: {Lit(insert.Empty)},");
                text.AppendLine($"    returning: {Lit(insert.Returning)},");
                text.AppendLine($"    read_back: {Lit(insert.ReadBack?.Sql ?? string.Empty)},");
                var key = insert.Mode == ApiInsertMode.ByKey ? insert.ReadBack!.Parameters.Select(p => p.Field) : [];
                Array(text, "    ", "key: &[", "],", [.. key.Select(names.Reference)]);
                text.AppendLine("};").AppendLine();
                break;

            case FlowStepKind.Update:
                BodyDefinition(text, body, endpoint, names);
                text.AppendLine($"const {constant}: Update = Update {{");
                text.AppendLine($"    prefix: {Lit(endpoint.UpdatePrefix!)},");
                Array(text, "    ", "matched: &[", "],", [.. endpoint.Match.Select(m => Lit(m.Field.Quoted))]);
                text.AppendLine("};").AppendLine();
                Constant(text, find, Lit(endpoint.Find!.Sql));
                text.AppendLine();
                break;
        }

        var reads = endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update
            || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Body);
        var parameters = new List<string> { "State(pool): State<Pool>" };
        if (endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Route))
        {
            parameters.Add("Path(route): Path<RouteValues>");
        }

        if (endpoint.Kind == FlowStepKind.List || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Query))
        {
            parameters.Add("Query(query): Query<QueryValues>");
        }

        if (reads)
        {
            parameters.Add("body: Bytes");
        }

        text.AppendLine($"/// {Doc(endpoint.Flow.Name)}: {endpoint.Method.ToString().ToUpperInvariant()} {Doc(endpoint.Route)}");
        var signature = $"async fn {handler}({string.Join(", ", parameters)}) -> Result<Response, Problem> {{";
        if (signature.Length <= MaxWidth)
        {
            text.AppendLine(signature);
        }
        else
        {
            text.AppendLine($"async fn {handler}(");
            parameters.ForEach(p => text.AppendLine($"    {p},"));
            text.AppendLine(") -> Result<Response, Problem> {");
        }

        var status = Number(endpoint.Status);
        var fromRow = $".try_map({type}::from_row)";
        if (endpoint.Kind == FlowStepKind.List)
        {
            text.AppendLine($"    let list = {constant}.query(&query)?;");
            text.AppendLine("    let mut connection = pool.acquire().await?;");
            Chain(text, "let items = ", "db::query", ["&list.sql", "list.parameters"], [fromRow, ".fetch_all(&mut *connection)", ".await?"]);
            text.AppendLine("    let page = Page::new(items, list.page, list.page_size);");
            text.AppendLine($"    Ok(http::answer({status}, &page))");
            text.AppendLine("}");
            return;
        }

        if (reads)
        {
            text.AppendLine("    let body = http::object(&body)?;");
        }

        var checks = endpoint.Inputs.Count > 0 || endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update;
        if (checks)
        {
            text.AppendLine("    let mut errors = Errors::default();");
        }

        var inputs = new Dictionary<FlowValue, string>();
        foreach (var input in endpoint.Inputs)
        {
            var variable = names.Input(endpoint, input.Value);
            inputs[input.Value] = variable;
            var field = names.Reference(input.Field);
            var name = Lit(input.Value.Name);
            var (function, arguments) = input.Value.Source switch
            {
                FlowValueSource.Route => ("http::route", new[] { "&route", Number(RouteIndex(endpoint, input.Value.Name)), name, field, "&mut errors" }),
                FlowValueSource.Query => ("http::query", new[] { "&query", name, field, "&mut errors" }),
                _ => ("http::body", new[] { "&body", name, field, "&mut errors" }),
            };
            Call(text, "    ", $"let {variable} = " + function, arguments, ";");
        }

        if (endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update)
        {
            text.AppendLine($"    let values = {body}.read(&body, &mut errors);");
        }

        if (checks)
        {
            text.AppendLine("    errors.check()?;");
        }

        if (endpoint.Kind == FlowStepKind.Update)
        {
            text.AppendLine("    if values.is_empty() {");
            text.AppendLine($"        return Err({body}.nothing_written());");
            text.AppendLine("    }");
        }

        if (checks)
        {
            text.AppendLine();
        }

        // A statement's values: each input moves into its last use and is cloned before.
        string Values(ApiStatement statement, bool keep) =>
            "[" + string.Join(", ", statement.Parameters.Select((p, i) =>
            {
                var variable = inputs[p.Value!];
                var later = keep || statement.Parameters.Skip(i + 1).Any(q => q.Value == p.Value);
                return later ? variable + ".clone()" : variable;
            })) + "]";

        switch (endpoint.Kind)
        {
            case FlowStepKind.Find:
                text.AppendLine("    let mut connection = pool.acquire().await?;");
                Chain(text, "let row = ", "db::query", [constant, Values(endpoint.Find!, keep: false)], [fromRow, ".fetch_optional(&mut *connection)", ".await?", ".ok_or(Problem::NotFound)?"]);
                text.AppendLine($"    Ok(http::answer({status}, &row))");
                break;

            case FlowStepKind.Delete:
                text.AppendLine("    let mut connection = pool.acquire().await?;");
                Chain(text, "let deleted = ", "db::query", [constant, Values(endpoint.Delete!, keep: false)], [".execute(&mut *connection)", ".await?", ".rows_affected()"]);
                text.AppendLine("    if deleted == 0 {");
                text.AppendLine("        return Err(Problem::NotFound);");
                text.AppendLine("    }");
                text.AppendLine($"    Ok(http::empty({status}))");
                break;

            case FlowStepKind.Update:
                var matched = "[" + string.Join(", ", endpoint.Match.Select(m => inputs[m.Value] + ".clone()")) + "]";
                Call(text, "    ", $"let (sql, parameters) = {constant}.statement", ["&values", matched], ";");
                text.AppendLine("    let mut connection = pool.acquire().await?;");
                Chain(text, "let updated = ", "db::query", ["&sql", "parameters"], [".execute(&mut *connection)", ".await?", ".rows_affected()"]);
                text.AppendLine("    if updated == 0 {");
                text.AppendLine("        return Err(Problem::NotFound);");
                text.AppendLine("    }");
                text.AppendLine();
                Chain(text, "let row = ", "db::query", [find, Values(endpoint.Find!, keep: false)], [fromRow, ".fetch_optional(&mut *connection)", ".await?", ".ok_or(Problem::NotFound)?"]);
                text.AppendLine($"    Ok(http::answer({status}, &row))");
                break;

            case FlowStepKind.Insert:
                text.AppendLine($"    let (sql, parameters) = {constant}.statement(&values);");
                text.AppendLine("    let mut connection = pool.acquire().await?;");
                if (endpoint.Insert!.Mode == ApiInsertMode.Returning)
                {
                    Chain(text, "let row = ", "db::query", ["&sql", "parameters"], [fromRow, ".fetch_one(&mut *connection)", ".await?"]);
                    text.AppendLine($"    Ok(http::answer({status}, &row))");
                    break;
                }

                Chain(text, string.Empty, "db::query", ["&sql", "parameters"], [".execute(&mut *connection)", ".await?"]);
                if (endpoint.Insert.Mode == ApiInsertMode.Echo)
                {
                    text.AppendLine($"    Ok(http::answer({status}, &Echo(&values)))");
                    break;
                }

                text.AppendLine($"    let (sql, parameters) = {constant}.read_back(&values);");
                Chain(text, "let row = ", "db::query", ["sql", "parameters"], [fromRow, ".fetch_optional(&mut *connection)", ".await?"]);
                text.AppendLine("    Ok(match row {");
                text.AppendLine($"        Some(row) => http::answer({status}, &row),");
                text.AppendLine($"        None => http::answer({status}, &Echo(&values)),");
                text.AppendLine("    })");
                break;
        }

        text.AppendLine("}");
    }

    private static void BodyDefinition(StringBuilder text, string constant, ApiEndpoint endpoint, RustNames names)
    {
        text.AppendLine($"const {constant}: Body = Body {{");
        Array(text, "    ", "written: &[", "],", [.. endpoint.Body.Select(names.Reference)]);
        Array(text, "    ", "validated: &[", "],", [.. endpoint.Validate.Select(names.Reference)]);
        text.AppendLine("};").AppendLine();
    }

    // The route parameter's position: axum's path may name it differently (see the router).
    private static int RouteIndex(ApiEndpoint endpoint, string name)
    {
        var parameters = FlowRoute.Parameters(endpoint.Route);
        for (var i = 0; i < parameters.Count; i++)
        {
            if (string.Equals(parameters[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The route '{endpoint.Route}' has no parameter '{name}'.");
    }

    private static string Shape(string route) =>
        "/" + string.Join('/', FlowRoute.Segments(route).Select(s => FlowRoute.ParameterName(s) is null ? s : "{}"));

    private static string Method(HttpVerb verb) => verb.ToString().ToLowerInvariant();

    private static string RustType(ApiField field)
    {
        var type = field.Kind switch
        {
            ApiValueKind.Integer => "i64",
            ApiValueKind.Decimal => "Decimal",
            ApiValueKind.Float => "f64",
            ApiValueKind.Boolean => "bool",
            ApiValueKind.Date => "NaiveDate",
            ApiValueKind.Time => "NaiveTime",
            ApiValueKind.DateTime => "NaiveDateTime",
            ApiValueKind.DateTimeOffset => "DateTime<FixedOffset>",
            ApiValueKind.Uuid => "Uuid",
            ApiValueKind.Binary => "Binary",
            ApiValueKind.Json => "serde_json::Value",
            _ => "String",
        };

        return field.Nullable ? $"Option<{type}>" : type;
    }

    // `const NAME: &str = "…";`, the literal on the next line when the line is too long.
    private static void Constant(StringBuilder text, string name, string literal)
    {
        var line = $"const {name}: &str = {literal};";
        text.AppendLine(line.Length <= MaxWidth ? line : $"const {name}: &str =\n    {literal};");
    }

    // A struct field of `Some("…")`, whose literal goes on its own line when the line is too long.
    private static void Some(StringBuilder text, string name, string literal)
    {
        var line = $"        {name}: Some({literal}),";
        text.AppendLine(line.Length <= MaxWidth ? line : $"        {name}: Some(\n            {literal},\n        ),");
    }

    // An array literal: on one line when it fits, else one item per line.
    private static void Array(StringBuilder text, string indent, string open, string close, IReadOnlyList<string> items)
    {
        var line = indent + open + string.Join(", ", items) + close;
        if (items.Count == 0 || (Width(items) <= ListWidth && line.Length <= MaxWidth))
        {
            text.AppendLine(line);
            return;
        }

        text.AppendLine(indent + open);
        foreach (var item in items)
        {
            text.AppendLine($"{indent}    {item},");
        }

        text.AppendLine(indent + close);
    }

    // A call (`lead(arguments)end`): on one line, on the line after a `let … =`, or one argument per line.
    private static void Call(StringBuilder text, string indent, string lead, IReadOnlyList<string> arguments, string end)
    {
        var call = $"({string.Join(", ", arguments)}){end}";
        var fits = Width(arguments) <= ListWidth;
        if (fits && (indent + lead + call).Length <= MaxWidth)
        {
            text.AppendLine(indent + lead + call);
            return;
        }

        var assignment = lead.StartsWith("let ", StringComparison.Ordinal) ? lead.IndexOf(" = ", StringComparison.Ordinal) : -1;
        if (fits && assignment > 0 && (indent + "    " + lead[(assignment + 3)..] + call).Length <= MaxWidth)
        {
            text.AppendLine(indent + lead[..(assignment + 2)]);
            text.AppendLine(indent + "    " + lead[(assignment + 3)..] + call);
            return;
        }

        text.AppendLine($"{indent}{lead}(");
        foreach (var argument in arguments)
        {
            text.AppendLine($"{indent}    {argument},");
        }

        text.AppendLine($"{indent}){end}");
    }

    // A statement in a handler of a call and the methods chained on it: on one line
    // when the chain is short, else a method per line.
    private static void Chain(StringBuilder text, string lead, string function, IReadOnlyList<string> arguments, IReadOnlyList<string> links)
    {
        const string indent = "    ";
        var root = $"{function}({string.Join(", ", arguments)})";
        var chain = root + string.Concat(links);
        if (chain.Length < ChainWidth && (indent + lead + chain + ";").Length <= MaxWidth)
        {
            text.AppendLine(indent + lead + chain + ";");
            return;
        }

        var linkIndent = indent + "    ";
        if (Width(arguments) <= ListWidth && (indent + lead + root).Length <= MaxWidth)
        {
            text.AppendLine(indent + lead + root);
        }
        else
        {
            text.AppendLine($"{indent}{lead}{function}(");
            foreach (var argument in arguments)
            {
                text.AppendLine($"{indent}    {argument},");
            }

            text.AppendLine($"{indent})");
            linkIndent = indent;
        }

        for (var i = 0; i < links.Count; i++)
        {
            text.AppendLine(linkIndent + links[i] + (i == links.Count - 1 ? ";" : string.Empty));
        }
    }

    private static int Width(IReadOnlyList<string> items) => items.Sum(i => i.Length) + (2 * Math.Max(0, items.Count - 1));

    private static string Braced(IReadOnlyList<string> items) => items.Count == 1 ? items[0] : "{" + string.Join(", ", items) + "}";

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Float(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text : text + ".0";
    }

    private static string Moment(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";

    // Text for a comment: one line, without backticks.
    private static string Doc(string text) => text.ReplaceLineEndings(" ").Replace('`', '\'');

    /// <summary>Writes a Rust string literal.</summary>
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
                _ when char.IsControl(c) => $"\\u{{{(int)c:x}}}",
                _ => c.ToString(),
            });
        }

        return text.Append('"').ToString();
    }

    // The Rust names of a plan's tables, columns, endpoints, and inputs: valid,
    // unique, and clear of the names the generated code itself uses.
    private sealed class RustNames
    {
        private static readonly HashSet<string> TakenTypes =
        [
            "Binary", "Body", "Bytes", "DateTime", "DbRow", "Debug", "Decimal", "Default", "Echo", "Err", "Errors", "Field",
            "FixedOffset", "Insert", "Kind", "List", "NaiveDate", "NaiveDateTime", "NaiveTime", "None", "Ok", "Option", "Page",
            "Path", "Pool", "Problem", "Query", "QueryValues", "Response", "Result", "RouteValues", "Router", "Self",
            "Serialize", "Some", "State", "String", "Update", "Uuid", "Value", "Vec",
        ];

        private static readonly HashSet<string> TakenHandlers = ["db", "delete", "get", "health", "http", "json", "patch", "post", "put", "router"];

        private static readonly HashSet<string> TakenLocals =
        [
            "body", "connection", "db", "deleted", "errors", "http", "items", "list", "page", "parameters", "pool", "query",
            "route", "row", "sql", "updated", "values",
        ];

        private readonly Dictionary<ApiEntity, string> _types = [];
        private readonly Dictionary<ApiField, (string Type, string Member, string Constant)> _fields = [];
        private readonly Dictionary<ApiEndpoint, string> _handlers = [];
        private readonly Dictionary<(ApiEndpoint, string), string> _constants = [];
        private readonly Dictionary<(ApiEndpoint, FlowValue), string> _inputs = [];

        public RustNames(ApiPlan plan)
        {
            var types = new HashSet<string>(TakenTypes, StringComparer.Ordinal);
            foreach (var entity in plan.Entities)
            {
                var type = Unique(TakenTypes.Contains(entity.TypeName) ? entity.TypeName + "Row" : entity.TypeName, string.Empty, types);
                _types[entity] = type;
                var members = new HashSet<string>(StringComparer.Ordinal);
                var constants = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in entity.Fields)
                {
                    var member = Unique(Snake(field.Name, "column"), "_", members);
                    var constant = Unique(member.TrimEnd('_').ToUpperInvariant(), "_", constants);
                    _fields[field] = (type, member, constant);
                }
            }

            var handlers = new HashSet<string>(TakenHandlers, StringComparer.Ordinal);
            var constantNames = new HashSet<string>(StringComparer.Ordinal);
            string[] suffixes = [string.Empty, "_BODY", "_FIND"];
            foreach (var endpoint in plan.Endpoints)
            {
                var handler = Snake(endpoint.Handler, "flow");
                handler = Unique(TakenHandlers.Contains(handler) || handler.EndsWith('_') ? handler.TrimEnd('_') + "_flow" : handler, "_", handlers);
                _handlers[endpoint] = handler;

                var stem = handler.ToUpperInvariant();
                var chosen = stem;
                for (var i = 2; suffixes.Any(s => constantNames.Contains(chosen + s)); i++)
                {
                    chosen = $"{stem}_{i}";
                }

                foreach (var suffix in suffixes)
                {
                    constantNames.Add(chosen + suffix);
                    _constants[(endpoint, suffix)] = chosen + suffix;
                }

                var locals = new HashSet<string>(TakenLocals, StringComparer.Ordinal);
                foreach (var input in endpoint.Inputs)
                {
                    var local = Snake(input.Value.Name, "input");
                    _inputs[(endpoint, input.Value)] = Unique(TakenLocals.Contains(local) ? local + "_value" : local, "_", locals);
                }
            }
        }

        public string Type(ApiEntity entity) => _types[entity];

        public string Member(ApiField field) => _fields[field].Member;

        public string Constant(ApiField field) => _fields[field].Constant;

        public string Reference(ApiField field) => $"&{_fields[field].Type}::{_fields[field].Constant}";

        public string Handler(ApiEndpoint endpoint) => _handlers[endpoint];

        public string Constant(ApiEndpoint endpoint, string suffix) => _constants[(endpoint, suffix)];

        public string Input(ApiEndpoint endpoint, FlowValue value) => _inputs[(endpoint, value)];

        // snake_case of ASCII letters and digits, never a keyword or starting with a digit.
        private static string Snake(string name, string fallback)
        {
            var words = new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]).ToSnakeCase();
            words = new string([.. words.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_')]).Trim('_');
            if (words.Length == 0)
            {
                return fallback;
            }

            if (char.IsAsciiDigit(words[0]))
            {
                words = fallback + "_" + words;
            }

            return Keywords.Contains(words) ? words + "_" : words;
        }

        private static string Unique(string name, string separator, HashSet<string> taken)
        {
            var candidate = name;
            for (var i = 2; !taken.Add(candidate); i++)
            {
                candidate = $"{name.TrimEnd('_')}{separator}{i}";
            }

            return candidate;
        }
    }

    private const string SqliteHead = """
        //! The database, SQLite through sqlx: the pool, statements, and reading columns.

        use chrono::{DateTime, FixedOffset, NaiveDate, NaiveDateTime, NaiveTime};
        use rust_decimal::Decimal;
        use sqlx::query::Query;
        use sqlx::sqlite::{SqliteArguments, SqliteConnectOptions, SqlitePoolOptions, SqliteRow};
        use sqlx::{Row, Sqlite};
        use uuid::Uuid;

        use crate::env;
        use crate::values::{self, Binary, Value};

        /// The database.
        pub type Db = Sqlite;

        /// A pool of connections.
        pub type Pool = sqlx::Pool<Db>;

        /// A row a query read.
        pub type DbRow = SqliteRow;

        /// A statement with its parameters.
        pub type DbQuery<'q> = Query<'q, Db, SqliteArguments<'q>>;

        """;

    private const string PostgresHead = """
        //! The database, PostgreSQL through sqlx: the pool, statements, and reading columns.

        use chrono::{DateTime, FixedOffset, NaiveDate, NaiveDateTime, NaiveTime, Utc};
        use rust_decimal::Decimal;
        use sqlx::postgres::{PgArguments, PgConnectOptions, PgPoolOptions, PgRow};
        use sqlx::query::Query;
        use sqlx::types::Json;
        use sqlx::{Column, Postgres, Row, TypeInfo};
        use uuid::Uuid;

        use crate::env;
        use crate::values::{Binary, Kind, Value};

        /// The database.
        pub type Db = Postgres;

        /// A pool of connections.
        pub type Pool = sqlx::Pool<Db>;

        /// A row a query read.
        pub type DbRow = PgRow;

        /// A statement with its parameters.
        pub type DbQuery<'q> = Query<'q, Db, PgArguments>;

        """;

    private const string MySqlHead = """
        //! The database, MySQL through sqlx: the pool, statements, and reading columns.

        use chrono::{DateTime, FixedOffset, NaiveDate, NaiveDateTime, NaiveTime, Utc};
        use rust_decimal::Decimal;
        use sqlx::mysql::{
            MySqlArguments, MySqlConnectOptions, MySqlDatabaseError, MySqlPoolOptions, MySqlRow,
        };
        use sqlx::query::Query;
        use sqlx::{MySql, Row};
        use uuid::Uuid;

        use crate::env;
        use crate::values::{self, Binary, Value};

        /// The database.
        pub type Db = MySql;

        /// A pool of connections.
        pub type Pool = sqlx::Pool<Db>;

        /// A row a query read.
        pub type DbRow = MySqlRow;

        /// A statement with its parameters.
        pub type DbQuery<'q> = Query<'q, Db, MySqlArguments>;

        """;

    private const string SqlitePool = """
        /// Makes the pool from the DB_* environment variables; it connects when first used.
        pub fn pool() -> Result<Pool, Box<dyn std::error::Error>> {
            let options = SqliteConnectOptions::new()
                .filename(env("DB_PATH", "app.db"))
                .create_if_missing(true)
                .foreign_keys(true);
            Ok(SqlitePoolOptions::new().connect_lazy_with(options))
        }

        """;

    private const string PostgresPool = """
        /// Makes the pool from the DB_* environment variables; it connects when first used.
        pub fn pool() -> Result<Pool, Box<dyn std::error::Error>> {
            let options = PgConnectOptions::new()
                .host(&env("DB_HOST", "localhost"))
                .port(env("DB_PORT", "5432").parse()?)
                .database(&env("DB_NAME", "postgres"))
                .username(&env("DB_USER", "postgres"))
                .password(&env("DB_PASSWORD", ""));
            Ok(PgPoolOptions::new().connect_lazy_with(options))
        }

        """;

    private const string MySqlPool = """
        /// Makes the pool from the DB_* environment variables; it connects when first used.
        pub fn pool() -> Result<Pool, Box<dyn std::error::Error>> {
            let mut options = MySqlConnectOptions::new()
                .host(&env("DB_HOST", "localhost"))
                .port(env("DB_PORT", "3306").parse()?)
                .username(&env("DB_USER", "root"))
                .password(&env("DB_PASSWORD", ""));
            let database = env("DB_NAME", "");
            if !database.is_empty() {
                options = options.database(&database);
            }
            Ok(MySqlPoolOptions::new().connect_lazy_with(options))
        }

        """;

    private const string DbInitialize = """
        /// Creates the schema when its first table is missing, unless DB_INIT is 0.
        pub async fn initialize(pool: &Pool) -> Result<(), sqlx::Error> {
            if env("DB_INIT", "1") == "0" {
                return Ok(());
            }
            let mut connection = pool.acquire().await?;
            if sqlx::raw_sql(PROBE).execute(&mut *connection).await.is_ok() {
                return Ok(());
            }
            for statement in SCHEMA {
                sqlx::raw_sql(statement).execute(&mut *connection).await?;
            }
            Ok(())
        }

        """;

    private const string DbQuery = """
        /// Makes a statement with its parameters, bound in order.
        pub fn query<'q>(sql: &'q str, parameters: impl IntoIterator<Item = Value>) -> DbQuery<'q> {
            parameters.into_iter().fold(sqlx::query(sql), bind)
        }

        """;

    private const string SqliteBind = """
        // SQLite keeps decimals, dates, times, UUIDs, and JSON as text.
        fn bind(query: DbQuery<'_>, value: Value) -> DbQuery<'_> {
            match value {
                Value::Null(_) => query.bind(None::<String>),
                Value::String(value) => query.bind(value),
                Value::Integer(value) => query.bind(value),
                Value::Decimal(value) => query.bind(value.to_string()),
                Value::Float(value) => query.bind(value),
                Value::Boolean(value) => query.bind(value),
                Value::Date(value) => query.bind(value.format("%Y-%m-%d").to_string()),
                Value::Time(value) => query.bind(value.format("%H:%M:%S%.f").to_string()),
                Value::DateTime(value) => query.bind(value.format("%Y-%m-%d %H:%M:%S%.f").to_string()),
                Value::DateTimeOffset(value) => {
                    query.bind(value.format("%Y-%m-%d %H:%M:%S%.f%:z").to_string())
                }
                Value::Uuid(value) => query.bind(value.to_string()),
                Value::Binary(value) => query.bind(value),
                Value::Json(value) => query.bind(value.to_string()),
            }
        }

        /// Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL).
        pub fn is_conflict(error: &sqlx::Error) -> bool {
            error
                .as_database_error()
                .and_then(|error| error.code())
                .and_then(|code| code.parse::<i32>().ok())
                .is_some_and(|code| code & 0xff == 19)
        }

        """;

    private const string PostgresBind = """
        fn bind(query: DbQuery<'_>, value: Value) -> DbQuery<'_> {
            match value {
                Value::Null(kind) => bind_null(query, kind),
                Value::String(value) => query.bind(value),
                Value::Integer(value) => query.bind(value),
                Value::Decimal(value) => query.bind(value),
                Value::Float(value) => query.bind(value),
                Value::Boolean(value) => query.bind(value),
                Value::Date(value) => query.bind(value),
                Value::Time(value) => query.bind(value),
                Value::DateTime(value) => query.bind(value),
                Value::DateTimeOffset(value) => query.bind(value),
                Value::Uuid(value) => query.bind(value),
                Value::Binary(value) => query.bind(value),
                Value::Json(value) => query.bind(Json(value)),
            }
        }

        // PostgreSQL types every parameter, NULL too.
        fn bind_null(query: DbQuery<'_>, kind: Kind) -> DbQuery<'_> {
            match kind {
                Kind::String => query.bind(None::<String>),
                Kind::Integer => query.bind(None::<i64>),
                Kind::Decimal => query.bind(None::<Decimal>),
                Kind::Float => query.bind(None::<f64>),
                Kind::Boolean => query.bind(None::<bool>),
                Kind::Date => query.bind(None::<NaiveDate>),
                Kind::Time => query.bind(None::<NaiveTime>),
                Kind::DateTime => query.bind(None::<NaiveDateTime>),
                Kind::DateTimeOffset => query.bind(None::<DateTime<Utc>>),
                Kind::Uuid => query.bind(None::<Uuid>),
                Kind::Binary => query.bind(None::<Vec<u8>>),
                Kind::Json => query.bind(None::<Json<serde_json::Value>>),
            }
        }

        /// Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL).
        pub fn is_conflict(error: &sqlx::Error) -> bool {
            error
                .as_database_error()
                .and_then(|error| error.code())
                .is_some_and(|code| code.starts_with("23"))
        }

        """;

    private const string MySqlBind = """
        // MySQL keeps UUIDs as CHAR(36) and takes JSON as text.
        fn bind(query: DbQuery<'_>, value: Value) -> DbQuery<'_> {
            match value {
                Value::Null(_) => query.bind(None::<String>),
                Value::String(value) => query.bind(value),
                Value::Integer(value) => query.bind(value),
                Value::Decimal(value) => query.bind(value),
                Value::Float(value) => query.bind(value),
                Value::Boolean(value) => query.bind(value),
                Value::Date(value) => query.bind(value),
                Value::Time(value) => query.bind(value),
                Value::DateTime(value) => query.bind(value),
                Value::DateTimeOffset(value) => query.bind(value.to_utc()),
                Value::Uuid(value) => query.bind(value.to_string()),
                Value::Binary(value) => query.bind(value),
                Value::Json(value) => query.bind(value.to_string()),
            }
        }

        /// Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL).
        pub fn is_conflict(error: &sqlx::Error) -> bool {
            error
                .as_database_error()
                .and_then(|error| error.try_downcast_ref::<MySqlDatabaseError>())
                .is_some_and(|error| matches!(error.number(), 1048 | 1062 | 1364 | 1451 | 1452))
        }

        """;

    private const string DbColumns = """
        /// Reads a column that cannot be NULL.
        pub fn column<T: FromColumn + Default>(row: &DbRow, index: usize) -> Result<T, sqlx::Error> {
            Ok(T::from_column(row, index)?.unwrap_or_default())
        }

        /// Reads a column that can be NULL.
        pub fn nullable<T: FromColumn>(row: &DbRow, index: usize) -> Result<Option<T>, sqlx::Error> {
            T::from_column(row, index)
        }

        /// A value read from a column, by the kind it travels as.
        pub trait FromColumn: Sized {
            /// Reads the column at an index: `None` when it is NULL.
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error>;
        }

        """;

    private const string SqliteColumns = """
        impl FromColumn for String {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for i64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for Decimal {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "a decimal", values::decimal)
            }
        }

        impl FromColumn for f64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for bool {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let text: Option<String> = row.try_get_unchecked(index)?;
                Ok(text.map(|text| {
                    matches!(text.as_str(), "1" | "true" | "t")
                        || text.parse::<f64>().is_ok_and(|number| number != 0.0)
                }))
            }
        }

        impl FromColumn for NaiveDate {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "a date", values::date)
            }
        }

        impl FromColumn for NaiveTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "a time", values::time)
            }
        }

        impl FromColumn for NaiveDateTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "a timestamp", values::datetime)
            }
        }

        impl FromColumn for DateTime<FixedOffset> {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "a timestamp", values::datetime_offset)
            }
        }

        impl FromColumn for Uuid {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let bytes: Option<Vec<u8>> = row.try_get_unchecked(index)?;
                bytes
                    .map(|bytes| values::uuid(&bytes).ok_or_else(|| invalid(index, "a UUID")))
                    .transpose()
            }
        }

        impl FromColumn for Binary {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let bytes: Option<Vec<u8>> = row.try_get_unchecked(index)?;
                Ok(bytes.map(Binary))
            }
        }

        impl FromColumn for serde_json::Value {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "JSON", |text| serde_json::from_str(text).ok())
            }
        }

        """;

    private const string PostgresColumns = """
        impl FromColumn for String {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for i64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                match type_name(row, index) {
                    "INT2" => Ok(row.try_get::<Option<i16>, _>(index)?.map(i64::from)),
                    "INT4" => Ok(row.try_get::<Option<i32>, _>(index)?.map(i64::from)),
                    _ => row.try_get(index),
                }
            }
        }

        impl FromColumn for Decimal {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get(index)
            }
        }

        impl FromColumn for f64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                match type_name(row, index) {
                    "FLOAT4" => Ok(row.try_get::<Option<f32>, _>(index)?.map(f64::from)),
                    _ => row.try_get(index),
                }
            }
        }

        impl FromColumn for bool {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get(index)
            }
        }

        impl FromColumn for NaiveDate {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get(index)
            }
        }

        impl FromColumn for NaiveTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get(index)
            }
        }

        impl FromColumn for NaiveDateTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                match type_name(row, index) {
                    "TIMESTAMPTZ" => {
                        let moment: Option<DateTime<Utc>> = row.try_get(index)?;
                        Ok(moment.map(|moment| moment.naive_utc()))
                    }
                    _ => row.try_get(index),
                }
            }
        }

        impl FromColumn for DateTime<FixedOffset> {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                match type_name(row, index) {
                    "TIMESTAMP" => {
                        let moment: Option<NaiveDateTime> = row.try_get(index)?;
                        Ok(moment.map(|moment| moment.and_utc().fixed_offset()))
                    }
                    _ => {
                        let moment: Option<DateTime<Utc>> = row.try_get(index)?;
                        Ok(moment.map(|moment| moment.fixed_offset()))
                    }
                }
            }
        }

        impl FromColumn for Uuid {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get(index)
            }
        }

        impl FromColumn for Binary {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let bytes: Option<Vec<u8>> = row.try_get(index)?;
                Ok(bytes.map(Binary))
            }
        }

        impl FromColumn for serde_json::Value {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                match type_name(row, index) {
                    "JSON" | "JSONB" => row.try_get(index),
                    _ => parsed(row, index, "JSON", |text| serde_json::from_str(text).ok()),
                }
            }
        }

        // The type of a column, as PostgreSQL names it (INT4, TIMESTAMPTZ, ...).
        fn type_name(row: &DbRow, index: usize) -> &str {
            row.column(index).type_info().name()
        }

        """;

    private const string MySqlColumns = """
        impl FromColumn for String {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for i64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for Decimal {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for f64 {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for bool {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let number: Option<i64> = row.try_get_unchecked(index)?;
                Ok(number.map(|number| number != 0))
            }
        }

        impl FromColumn for NaiveDate {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for NaiveTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for NaiveDateTime {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                row.try_get_unchecked(index)
            }
        }

        impl FromColumn for DateTime<FixedOffset> {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let moment: Option<DateTime<Utc>> = row.try_get_unchecked(index)?;
                Ok(moment.map(|moment| moment.fixed_offset()))
            }
        }

        impl FromColumn for Uuid {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let bytes: Option<Vec<u8>> = row.try_get_unchecked(index)?;
                bytes
                    .map(|bytes| values::uuid(&bytes).ok_or_else(|| invalid(index, "a UUID")))
                    .transpose()
            }
        }

        impl FromColumn for Binary {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                let bytes: Option<Vec<u8>> = row.try_get_unchecked(index)?;
                Ok(bytes.map(Binary))
            }
        }

        impl FromColumn for serde_json::Value {
            fn from_column(row: &DbRow, index: usize) -> Result<Option<Self>, sqlx::Error> {
                parsed(row, index, "JSON", |text| serde_json::from_str(text).ok())
            }
        }

        """;

    private const string DbHelpers = """
        // Reads a column kept as text.
        fn parsed<T>(
            row: &DbRow,
            index: usize,
            what: &str,
            parse: impl Fn(&str) -> Option<T>,
        ) -> Result<Option<T>, sqlx::Error> {
            let text: Option<String> = row.try_get_unchecked(index)?;
            text.map(|text| parse(&text).ok_or_else(|| invalid(index, what)))
                .transpose()
        }

        fn invalid(index: usize, what: &str) -> sqlx::Error {
            sqlx::Error::ColumnDecode {
                index: index.to_string(),
                source: format!("the value is not {what}").into(),
            }
        }

        """;

    private const string MainFile = """
        #[tokio::main]
        async fn main() {
            if let Err(error) = __CRATE__::run().await {
                eprintln!("{error}");
                std::process::exit(1);
            }
        }

        """;

    private const string LibFile = """
        //! The `__SCHEMA__` API, generated by Bengine. The schema is the source: change it
        //! and generate again rather than editing this code.

        pub mod db;
        pub mod endpoints;
        pub mod http;
        pub mod models;
        pub mod steps;
        pub mod values;

        use std::error::Error;

        /// Starts the API: creates the schema when it is missing, then serves until stopped.
        pub async fn run() -> Result<(), Box<dyn Error>> {
            let pool = db::pool()?;
            db::initialize(&pool).await?;

            let host = env("HOST", "127.0.0.1");
            let port: u16 = env("PORT", "8080").parse()?;
            let listener = tokio::net::TcpListener::bind((host.as_str(), port)).await?;
            println!("Listening on http://{host}:{port}");
            axum::serve(listener, endpoints::router().with_state(pool)).await?;
            Ok(())
        }

        /// Reads an environment variable, or the fallback when it is unset or empty.
        pub fn env(name: &str, fallback: &str) -> String {
            std::env::var(name)
                .ok()
                .filter(|value| !value.is_empty())
                .unwrap_or_else(|| fallback.to_owned())
        }

        """;

    private const string ValuesFile = """
        //! Values as requests carry them and statements bind them: the contract every
        //! Bengine API keeps, whatever its language.

        use std::collections::HashMap;
        use std::str::FromStr;
        use std::sync::{LazyLock, Mutex, PoisonError};

        use base64::Engine;
        use base64::engine::general_purpose::STANDARD;
        use chrono::{DateTime, FixedOffset, NaiveDate, NaiveDateTime, NaiveTime, TimeDelta, Utc};
        use regex::Regex;
        use rust_decimal::Decimal;
        use rust_decimal::prelude::ToPrimitive;
        use serde::{Serialize, Serializer};
        use serde_json::Value as Json;
        use uuid::Uuid;

        /// How a value travels in JSON.
        #[derive(Clone, Copy, Debug, PartialEq, Eq)]
        pub enum Kind {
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

        impl Kind {
            /// Says what a value of the kind looks like, for an error message.
            pub fn describe(self) -> &'static str {
                match self {
                    Kind::String => "a string",
                    Kind::Integer => "an integer",
                    Kind::Decimal | Kind::Float => "a number",
                    Kind::Boolean => "true or false",
                    Kind::Date => "a date (YYYY-MM-DD)",
                    Kind::Time => "a time (HH:MM:SS)",
                    Kind::DateTime => "a timestamp (YYYY-MM-DDTHH:MM:SS)",
                    Kind::DateTimeOffset => "a timestamp with an offset (YYYY-MM-DDTHH:MM:SS+HH:MM)",
                    Kind::Uuid => "a UUID",
                    Kind::Binary => "base64",
                    Kind::Json => "JSON",
                }
            }
        }

        /// A column a request reads or writes, and the rules its value follows.
        #[derive(Debug)]
        pub struct Field {
            /// The column's name: the JSON key, the body field, and the query parameter.
            pub name: &'static str,
            /// The column's name, quoted for the database.
            pub column: &'static str,
            pub kind: Kind,
            pub nullable: bool,
            /// A request must give a value: the column is NOT NULL, without a default.
            pub required: bool,
            pub max_length: Option<usize>,
            pub min_length: Option<usize>,
            pub pattern: Option<&'static str>,
            pub allow_empty: bool,
            pub min: Option<f64>,
            pub max: Option<f64>,
            pub allow_negative: bool,
            /// The earliest moment allowed, in RFC 3339.
            pub earliest: Option<&'static str>,
            /// The latest moment allowed, in RFC 3339.
            pub latest: Option<&'static str>,
            pub allow_future: bool,
            pub allow_past: bool,
        }

        impl Field {
            /// A field without rules: a definition takes from it the rules it does not set.
            pub const DEFAULT: Field = Field {
                name: "",
                column: "",
                kind: Kind::String,
                nullable: true,
                required: false,
                max_length: None,
                min_length: None,
                pattern: None,
                allow_empty: true,
                min: None,
                max: None,
                allow_negative: true,
                earliest: None,
                latest: None,
                allow_future: true,
                allow_past: true,
            };

            /// Checks a value against the field's rules: what is wrong with it, if anything.
            pub fn problems(&self, value: &Value) -> Vec<String> {
                let mut problems = Vec::new();
                match value {
                    Value::String(text) if self.kind == Kind::String => {
                        self.check_text(text, &mut problems)
                    }
                    Value::Integer(number) => self.check_number(*number as f64, &mut problems),
                    Value::Decimal(number) => {
                        self.check_number(number.to_f64().unwrap_or_default(), &mut problems)
                    }
                    Value::Float(number) => self.check_number(*number, &mut problems),
                    Value::Date(date) => {
                        self.check_moment(date.and_time(NaiveTime::MIN).and_utc(), &mut problems)
                    }
                    Value::DateTime(moment) => self.check_moment(moment.and_utc(), &mut problems),
                    Value::DateTimeOffset(moment) => self.check_moment(moment.to_utc(), &mut problems),
                    _ => {}
                }
                problems
            }

            fn check_text(&self, text: &str, problems: &mut Vec<String>) {
                let length = text.chars().count();
                if !self.allow_empty && text.is_empty() {
                    problems.push("cannot be empty.".to_owned());
                }
                if let Some(min) = self.min_length.filter(|&min| length < min) {
                    problems.push(format!("is shorter than {min} characters."));
                }
                if let Some(max) = self.max_length.filter(|&max| length > max) {
                    problems.push(format!("is longer than {max} characters."));
                }
                if self
                    .pattern
                    .and_then(regex)
                    .is_some_and(|regex| !regex.is_match(text))
                {
                    problems.push("does not have the expected format.".to_owned());
                }
            }

            fn check_number(&self, number: f64, problems: &mut Vec<String>) {
                if !self.allow_negative && number < 0.0 {
                    problems.push("cannot be negative.".to_owned());
                }
                if let Some(min) = self.min.filter(|&min| number < min) {
                    problems.push(format!("is less than {min}."));
                }
                if let Some(max) = self.max.filter(|&max| number > max) {
                    problems.push(format!("is more than {max}."));
                }
            }

            fn check_moment(&self, moment: DateTime<Utc>, problems: &mut Vec<String>) {
                let now = Utc::now();
                if let Some(earliest) = self
                    .earliest
                    .filter(|&limit| instant(limit).is_some_and(|limit| moment < limit))
                {
                    problems.push(format!("is before {earliest}."));
                }
                if let Some(latest) = self
                    .latest
                    .filter(|&limit| instant(limit).is_some_and(|limit| moment > limit))
                {
                    problems.push(format!("is after {latest}."));
                }
                if !self.allow_future && moment > now {
                    problems.push("cannot be in the future.".to_owned());
                }
                if !self.allow_past && moment < now - TimeDelta::minutes(1) {
                    problems.push("cannot be in the past.".to_owned());
                }
            }
        }

        /// A body field a step writes, with its value.
        pub type Written = (&'static Field, Value);

        /// A value of a request, typed by the column it is written to or compared with.
        #[derive(Clone, Debug)]
        pub enum Value {
            Null(Kind),
            String(String),
            Integer(i64),
            Decimal(Decimal),
            Float(f64),
            Boolean(bool),
            Date(NaiveDate),
            Time(NaiveTime),
            DateTime(NaiveDateTime),
            DateTimeOffset(DateTime<FixedOffset>),
            Uuid(Uuid),
            Binary(Vec<u8>),
            Json(Json),
        }

        impl Value {
            /// Reads a JSON value as a kind, or `None` when it is not one.
            pub fn from_json(json: &Json, kind: Kind) -> Option<Value> {
                match (kind, json) {
                    (_, Json::Null) => Some(Value::Null(kind)),
                    (Kind::Json, _) => Some(Value::Json(json.clone())),
                    (Kind::Integer, Json::Number(number)) => number.as_i64().map(Value::Integer),
                    (Kind::Decimal, Json::Number(number)) => {
                        decimal(&number.to_string()).map(Value::Decimal)
                    }
                    (Kind::Float, Json::Number(number)) => number.as_f64().map(Value::Float),
                    (Kind::Boolean, Json::Bool(flag)) => Some(Value::Boolean(*flag)),
                    (Kind::Integer | Kind::Decimal | Kind::Float | Kind::Boolean, _) => None,
                    (_, Json::String(text)) => Value::from_text(text, kind),
                    _ => None,
                }
            }

            /// Reads the text of a route or query parameter as a kind, or `None` when it is not one.
            pub fn from_text(text: &str, kind: Kind) -> Option<Value> {
                Some(match kind {
                    Kind::String => Value::String(text.to_owned()),
                    Kind::Integer => Value::Integer(text.trim().parse().ok()?),
                    Kind::Decimal => Value::Decimal(decimal(text.trim())?),
                    Kind::Float => Value::Float(text.trim().parse().ok()?),
                    Kind::Boolean => Value::Boolean(match text {
                        "true" | "1" => true,
                        "false" | "0" => false,
                        _ => return None,
                    }),
                    Kind::Date if text.len() == 10 => Value::Date(date(text)?),
                    Kind::Date => return None,
                    Kind::Time => Value::Time(time(text)?),
                    Kind::DateTime => Value::DateTime(datetime(text)?),
                    Kind::DateTimeOffset => Value::DateTimeOffset(datetime_offset(text)?),
                    Kind::Uuid => Value::Uuid(Uuid::parse_str(text).ok()?),
                    Kind::Binary => Value::Binary(STANDARD.decode(text).ok()?),
                    Kind::Json => {
                        Value::Json(serde_json::from_str(text).unwrap_or(Json::String(text.to_owned())))
                    }
                })
            }
        }

        impl Serialize for Value {
            fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                match self {
                    Value::Null(_) => serializer.serialize_none(),
                    Value::String(value) => value.serialize(serializer),
                    Value::Integer(value) => value.serialize(serializer),
                    Value::Decimal(value) => Serialize::serialize(value, serializer),
                    Value::Float(value) => value.serialize(serializer),
                    Value::Boolean(value) => value.serialize(serializer),
                    Value::Date(value) => value.serialize(serializer),
                    Value::Time(value) => value.serialize(serializer),
                    Value::DateTime(value) => value.serialize(serializer),
                    Value::DateTimeOffset(value) => value.serialize(serializer),
                    Value::Uuid(value) => value.serialize(serializer),
                    Value::Binary(value) => serializer.serialize_str(&STANDARD.encode(value)),
                    Value::Json(value) => value.serialize(serializer),
                }
            }
        }

        /// Bytes, which travel in JSON as base64.
        #[derive(Clone, Debug, Default)]
        pub struct Binary(pub Vec<u8>);

        impl Serialize for Binary {
            fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                serializer.serialize_str(&STANDARD.encode(&self.0))
            }
        }

        /// Reads a decimal, in plain or scientific notation.
        pub fn decimal(text: &str) -> Option<Decimal> {
            Decimal::from_str(text)
                .or_else(|_| Decimal::from_scientific(text))
                .ok()
        }

        /// Reads a date: `YYYY-MM-DD`, or the date of a timestamp.
        pub fn date(text: &str) -> Option<NaiveDate> {
            NaiveDate::parse_from_str(text, "%Y-%m-%d")
                .ok()
                .or_else(|| datetime(text).map(|moment| moment.date()))
        }

        /// Reads a time of day: `HH:MM:SS`, with or without a fraction, or `HH:MM`.
        pub fn time(text: &str) -> Option<NaiveTime> {
            NaiveTime::parse_from_str(text, "%H:%M:%S%.f")
                .or_else(|_| NaiveTime::parse_from_str(text, "%H:%M"))
                .ok()
        }

        /// Reads a timestamp without an offset, with `T` or a space between the date and
        /// the time; a date alone is its midnight, and a timestamp with an offset is read in UTC.
        pub fn datetime(text: &str) -> Option<NaiveDateTime> {
            const FORMATS: [&str; 4] = [
                "%Y-%m-%dT%H:%M:%S%.f",
                "%Y-%m-%d %H:%M:%S%.f",
                "%Y-%m-%dT%H:%M",
                "%Y-%m-%d %H:%M",
            ];
            FORMATS
                .iter()
                .find_map(|format| NaiveDateTime::parse_from_str(text, format).ok())
                .or_else(|| {
                    NaiveDate::parse_from_str(text, "%Y-%m-%d")
                        .ok()
                        .map(|date| date.and_time(NaiveTime::MIN))
                })
                .or_else(|| with_offset(text).map(|moment| moment.naive_utc()))
        }

        /// Reads a timestamp with an offset (`Z` or `+HH:MM`); one without is in UTC.
        pub fn datetime_offset(text: &str) -> Option<DateTime<FixedOffset>> {
            with_offset(text).or_else(|| datetime(text).map(|moment| moment.and_utc().fixed_offset()))
        }

        /// Reads a UUID kept as 16 bytes or as text.
        pub fn uuid(bytes: &[u8]) -> Option<Uuid> {
            Uuid::from_slice(bytes)
                .or_else(|_| Uuid::try_parse_ascii(bytes))
                .ok()
        }

        fn with_offset(text: &str) -> Option<DateTime<FixedOffset>> {
            DateTime::parse_from_rfc3339(text)
                .or_else(|_| DateTime::parse_from_str(text, "%Y-%m-%d %H:%M:%S%.f%z"))
                .ok()
        }

        fn instant(text: &str) -> Option<DateTime<Utc>> {
            DateTime::parse_from_rfc3339(text)
                .ok()
                .map(|moment| moment.to_utc())
        }

        // A pattern is compiled once; one the regex crate cannot compile checks nothing.
        fn regex(pattern: &'static str) -> Option<Regex> {
            static CACHE: LazyLock<Mutex<HashMap<&str, Option<Regex>>>> = LazyLock::new(Default::default);
            let mut cache = CACHE.lock().unwrap_or_else(PoisonError::into_inner);
            cache
                .entry(pattern)
                .or_insert_with(|| Regex::new(pattern).ok())
                .clone()
        }

        """;

    private const string HttpFile = """
        //! Reads requests and writes answers the same way for every endpoint.

        use std::collections::HashMap;

        use axum::Json;
        use axum::http::StatusCode;
        use axum::response::{IntoResponse, Response};
        use serde::{Serialize, Serializer};
        use serde_json::{Map, Value as JsonValue, json};

        use crate::db;
        use crate::values::{Field, Value, Written};

        /// A route's parameters, in the route's order.
        pub type RouteValues = Vec<(String, String)>;

        /// The query string's parameters.
        pub type QueryValues = HashMap<String, String>;

        /// A request body: a JSON object.
        pub type Object = Map<String, JsonValue>;

        /// What is wrong with a request, field by field.
        #[derive(Debug, Default)]
        pub struct Errors(Vec<(String, Vec<String>)>);

        impl Errors {
            /// Adds what is wrong with a field.
            pub fn add(&mut self, field: &str, message: impl Into<String>) {
                match self.0.iter_mut().find(|(name, _)| name == field) {
                    Some((_, messages)) => messages.push(message.into()),
                    None => self.0.push((field.to_owned(), vec![message.into()])),
                }
            }

            /// Fails with a 400 answer when anything is wrong.
            pub fn check(self) -> Result<(), Problem> {
                if self.0.is_empty() {
                    Ok(())
                } else {
                    Err(Problem::Invalid(self))
                }
            }
        }

        impl Serialize for Errors {
            fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                serializer.collect_map(self.0.iter().map(|(name, messages)| (name, messages)))
            }
        }

        /// Why an endpoint does not answer with its flow's result.
        #[derive(Debug)]
        pub enum Problem {
            /// The request is not valid, field by field (400).
            Invalid(Errors),
            /// The request is not valid (400).
            Bad(String),
            /// No row matches (404).
            NotFound,
            /// The database failed: 409 when it refused a change for a constraint, 500 otherwise.
            Database(sqlx::Error),
        }

        impl From<sqlx::Error> for Problem {
            fn from(error: sqlx::Error) -> Self {
                Problem::Database(error)
            }
        }

        impl IntoResponse for Problem {
            fn into_response(self) -> Response {
                let (status, body) = match self {
                    Problem::Invalid(errors) => (
                        StatusCode::BAD_REQUEST,
                        json!({ "error": "The request is not valid.", "errors": errors }),
                    ),
                    Problem::Bad(message) => (StatusCode::BAD_REQUEST, json!({ "error": message })),
                    Problem::NotFound => (StatusCode::NOT_FOUND, json!({ "error": "Not found." })),
                    Problem::Database(error) => {
                        let status = if db::is_conflict(&error) {
                            StatusCode::CONFLICT
                        } else {
                            eprintln!("{error}");
                            StatusCode::INTERNAL_SERVER_ERROR
                        };
                        let message = match error.as_database_error() {
                            Some(database) => database.message().to_owned(),
                            None => error.to_string(),
                        };
                        (status, json!({ "error": message }))
                    }
                };
                (status, Json(body)).into_response()
            }
        }

        /// Reads the body, which must be a JSON object.
        pub fn object(body: &[u8]) -> Result<Object, Problem> {
            match serde_json::from_slice(body) {
                Ok(JsonValue::Object(object)) => Ok(object),
                Ok(_) => Err(Problem::Bad("The body is a JSON object.".to_owned())),
                Err(_) => Err(Problem::Bad("The body is not JSON.".to_owned())),
            }
        }

        /// Reads the route parameter at a position as a field's kind.
        pub fn route(
            route: &RouteValues,
            index: usize,
            name: &str,
            field: &Field,
            errors: &mut Errors,
        ) -> Value {
            text(
                route.get(index).map(|(_, value)| value.as_str()),
                name,
                field,
                errors,
            )
        }

        /// Reads a query parameter as a field's kind.
        pub fn query(query: &QueryValues, name: &str, field: &Field, errors: &mut Errors) -> Value {
            text(query.get(name).map(String::as_str), name, field, errors)
        }

        /// Reads a body field as a field's kind.
        pub fn body(body: &Object, name: &str, field: &Field, errors: &mut Errors) -> Value {
            let Some(json) = body.get(name) else {
                errors.add(name, "is required.");
                return Value::Null(field.kind);
            };
            Value::from_json(json, field.kind).unwrap_or_else(|| {
                errors.add(name, format!("must be {}.", field.kind.describe()));
                Value::Null(field.kind)
            })
        }

        /// Reads the text of a route or query parameter as a field's kind.
        pub fn text(text: Option<&str>, name: &str, field: &Field, errors: &mut Errors) -> Value {
            let Some(text) = text else {
                errors.add(name, "is required.");
                return Value::Null(field.kind);
            };
            Value::from_text(text, field.kind).unwrap_or_else(|| {
                errors.add(name, format!("must be {}.", field.kind.describe()));
                Value::Null(field.kind)
            })
        }

        /// Reads a whole-number query parameter from 1 to a limit.
        pub fn number(
            query: &QueryValues,
            name: &str,
            fallback: i64,
            max: i64,
            errors: &mut Errors,
        ) -> i64 {
            let Some(text) = query.get(name) else {
                return fallback;
            };
            match text.trim().parse() {
                Ok(number) if (1..=max).contains(&number) => number,
                _ => {
                    errors.add(name, format!("must be a whole number from 1 to {max}."));
                    fallback
                }
            }
        }

        /// The values an insert wrote, answered when its row cannot be read back.
        pub struct Echo<'a>(pub &'a [Written]);

        impl Serialize for Echo<'_> {
            fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                serializer.collect_map(self.0.iter().map(|(field, value)| (field.name, value)))
            }
        }

        /// Answers with a value as JSON, or with no body for 204.
        pub fn answer<T: Serialize>(status: u16, value: &T) -> Response {
            let status = StatusCode::from_u16(status).unwrap_or(StatusCode::OK);
            if status == StatusCode::NO_CONTENT {
                status.into_response()
            } else {
                (status, Json(value)).into_response()
            }
        }

        /// Answers with no body.
        pub fn empty(status: u16) -> Response {
            StatusCode::from_u16(status)
                .unwrap_or(StatusCode::OK)
                .into_response()
        }

        """;

    private const string StepsFile = """
        //! The steps of the schema's flows: what each reads from a request, and the SQL
        //! it runs, built for the fields the request has.

        use serde::Serialize;

        use crate::db;
        use crate::http::{self, Errors, Object, Problem, QueryValues};
        use crate::values::{Field, Value, Written};

        /// The most rows a page may hold.
        pub const MAX_PAGE_SIZE: i64 = __MAX_PAGE_SIZE__;

        /// The body fields an insert or update writes, and those a Validate step checks.
        pub struct Body {
            pub written: &'static [&'static Field],
            pub validated: &'static [&'static Field],
        }

        impl Body {
            /// Reads the written fields the body has, and checks the validated ones:
            /// present when required, and within their rules.
            pub fn read(&self, body: &Object, errors: &mut Errors) -> Vec<Written> {
                let mut values = Vec::new();
                let unwritten = self
                    .validated
                    .iter()
                    .filter(|&&field| !has(self.written, field));
                for &field in self.written.iter().chain(unwritten) {
                    let check = has(self.validated, field);
                    let write = has(self.written, field);
                    let Some(json) = body.get(field.name) else {
                        if check && field.required {
                            errors.add(field.name, "is required.");
                        }
                        continue;
                    };
                    let Some(value) = Value::from_json(json, field.kind) else {
                        errors.add(field.name, format!("must be {}.", field.kind.describe()));
                        continue;
                    };
                    if let Value::Null(_) = value {
                        if !field.nullable {
                            errors.add(field.name, "cannot be null.");
                        } else if write {
                            values.push((field, value));
                        }
                        continue;
                    }
                    if check {
                        for problem in field.problems(&value) {
                            errors.add(field.name, problem);
                        }
                    }
                    if write {
                        values.push((field, value));
                    }
                }
                values
            }

            /// The answer to an update whose body has none of the fields it writes.
            pub fn nothing_written(&self) -> Problem {
                let names: Vec<&str> = self.written.iter().map(|field| field.name).collect();
                Problem::Bad(format!(
                    "The body has none of the fields this update writes: {}.",
                    names.join(", ")
                ))
            }
        }

        /// How a list endpoint filters, sorts, and pages.
        pub struct List {
            /// `SELECT … FROM …`, to which the filters, order, and page are added.
            pub select: &'static str,
            /// The columns the query string may filter on, by equality.
            pub filters: &'static [&'static Field],
            /// The columns `?sort=` may name (`-name` sorts descending).
            pub sorts: &'static [&'static Field],
            /// The order without `?sort=`, which also ends every other order.
            pub order: &'static str,
            /// The page size without `?pageSize=`.
            pub page_size: i64,
        }

        /// A list query for one request.
        pub struct ListQuery {
            pub sql: String,
            pub parameters: Vec<Value>,
            pub page: i64,
            pub page_size: i64,
        }

        impl List {
            /// Reads the page, filters, and order a request asks for into a query.
            pub fn query(&self, query: &QueryValues) -> Result<ListQuery, Problem> {
                let mut errors = Errors::default();
                let page = http::number(query, "page", 1, i32::MAX.into(), &mut errors);
                let page_size = http::number(
                    query,
                    "pageSize",
                    self.page_size,
                    MAX_PAGE_SIZE,
                    &mut errors,
                );
                let mut conditions = Vec::new();
                let mut parameters = Vec::new();
                for &field in self.filters {
                    if query.contains_key(field.name) {
                        conditions.push(format!(
                            "{} = {}",
                            field.column,
                            db::placeholder(parameters.len())
                        ));
                        parameters.push(http::query(query, field.name, field, &mut errors));
                    }
                }
                let order = self.order(query, &mut errors);
                errors.check()?;

                let mut sql = self.select.to_owned();
                if !conditions.is_empty() {
                    sql = format!("{sql} WHERE {}", conditions.join(" AND "));
                }
                // One row more than the page holds tells whether more follow.
                let page_sql = db::page(page_size + 1, (page - 1) * page_size);
                sql = format!("{sql} ORDER BY {order}{page_sql}");
                Ok(ListQuery {
                    sql,
                    parameters,
                    page,
                    page_size,
                })
            }

            // ?sort=column (or -column) first, then the default order, so pages are stable.
            fn order(&self, query: &QueryValues, errors: &mut Errors) -> String {
                let Some(sort) = query.get("sort").filter(|sort| !sort.is_empty()) else {
                    return self.order.to_owned();
                };
                let name = sort.trim_start_matches('-');
                let Some(field) = self.sorts.iter().find(|field| field.name == name) else {
                    let names: Vec<&str> = self.sorts.iter().map(|field| field.name).collect();
                    if names.is_empty() {
                        errors.add("sort", "is not available.");
                    } else {
                        errors.add("sort", format!("can be one of: {}.", names.join(", ")));
                    }
                    return self.order.to_owned();
                };
                let direction = if sort.starts_with('-') { "DESC" } else { "ASC" };
                let rest = self
                    .order
                    .split(", ")
                    .filter(|column| *column != field.column);
                let mut order = vec![format!("{} {direction}", field.column)];
                order.extend(rest.map(str::to_owned));
                order.join(", ")
            }
        }

        /// A page of a list.
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        pub struct Page<T> {
            pub items: Vec<T>,
            pub page: i64,
            pub page_size: i64,
            pub has_more: bool,
        }

        impl<T> Page<T> {
            /// Makes a page of the rows a list query read: one more than the page holds when more follow.
            pub fn new(mut items: Vec<T>, page: i64, page_size: i64) -> Self {
                let size = usize::try_from(page_size).unwrap_or(usize::MAX);
                let has_more = items.len() > size;
                items.truncate(size);
                Page {
                    items,
                    page,
                    page_size,
                    has_more,
                }
            }
        }

        /// How an insert endpoint writes its row and reads it back.
        pub struct Insert {
            /// `INSERT INTO table`.
            pub into: &'static str,
            /// What goes between the column list and `VALUES`, or nothing.
            pub output: &'static str,
            /// What follows `into` (and `output`) when the body has no fields at all.
            pub empty: &'static str,
            /// What ends the statement (`RETURNING …`), or nothing.
            pub returning: &'static str,
            /// The query that reads the row back when the insert does not return it, or nothing.
            pub read_back: &'static str,
            /// The key fields the read-back query takes, from the written values.
            pub key: &'static [&'static Field],
        }

        impl Insert {
            /// Writes the statement for the fields the body has, with its parameters.
            pub fn statement(&self, values: &[Written]) -> (String, Vec<Value>) {
                let (into, output, returning) = (self.into, self.output, self.returning);
                if values.is_empty() {
                    return (
                        format!("{into}{output}{}{returning}", self.empty),
                        Vec::new(),
                    );
                }
                let columns: Vec<&str> = values.iter().map(|(field, _)| field.column).collect();
                let placeholders: Vec<String> = (0..values.len()).map(db::placeholder).collect();
                let sql = format!(
                    "{into} ({}){output} VALUES ({}){returning}",
                    columns.join(", "),
                    placeholders.join(", ")
                );
                (sql, parameters(values))
            }

            /// The query that reads the row back, with its parameters.
            pub fn read_back(&self, values: &[Written]) -> (&'static str, Vec<Value>) {
                let key = self.key.iter().map(|&field| {
                    values
                        .iter()
                        .find(|(written, _)| written.name == field.name)
                        .map_or(Value::Null(field.kind), |(_, value)| value.clone())
                });
                (self.read_back, key.collect())
            }
        }

        /// How an update endpoint writes its row.
        pub struct Update {
            /// `UPDATE table SET `.
            pub prefix: &'static str,
            /// The quoted columns the row is matched by.
            pub matched: &'static [&'static str],
        }

        impl Update {
            /// Writes the statement for the fields the body has, with its parameters: the
            /// written values, then the values of the match.
            pub fn statement(
                &self,
                values: &[Written],
                matched: impl IntoIterator<Item = Value>,
            ) -> (String, Vec<Value>) {
                let set: Vec<String> = values
                    .iter()
                    .enumerate()
                    .map(|(index, (field, _))| format!("{} = {}", field.column, db::placeholder(index)))
                    .collect();
                let conditions: Vec<String> = self
                    .matched
                    .iter()
                    .enumerate()
                    .map(|(index, column)| format!("{column} = {}", db::placeholder(values.len() + index)))
                    .collect();
                let sql = format!(
                    "{}{} WHERE {}",
                    self.prefix,
                    set.join(", "),
                    conditions.join(" AND ")
                );
                let mut parameters = parameters(values);
                parameters.extend(matched);
                (sql, parameters)
            }
        }

        fn has(fields: &[&Field], field: &Field) -> bool {
            fields.iter().any(|other| other.name == field.name)
        }

        fn parameters(values: &[Written]) -> Vec<Value> {
            values.iter().map(|(_, value)| value.clone()).collect()
        }

        """;
}
