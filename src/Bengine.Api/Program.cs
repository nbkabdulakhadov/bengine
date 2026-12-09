using System.Text.Json;
using Bengine.Enums;
using Bengine.Flows;
using Bengine.Generators;
using Bengine.Generators.Api;
using Bengine.Generators.Languages;
using Bengine.Generators.Migrations;
using Bengine.Generators.Sql;
using Bengine.Models;
using Bengine.Parsing;
using Bengine.Running;
using Bengine.Serialization;
using Bengine.Validation;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5099");

// Serialize enums by name so responses carry "Error"/"Warning" and provider /
// language names rather than opaque numbers.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(
        new System.Text.Json.Serialization.JsonStringEnumConverter()));

const string DevCors = "designer";
builder.Services.AddCors(options =>
    options.AddPolicy(DevCors, policy =>
        policy.WithOrigins("http://localhost:5173", "http://localhost:4173")
            .AllowAnyHeader()
            .AllowAnyMethod()));

builder.Services.AddSingleton<RunManager>();

var app = builder.Build();
app.UseCors(DevCors);
app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<RunManager>().StopAll());

// --- Metadata endpoints ---
app.MapGet("/api/providers", () => Enum.GetNames<DatabaseProvider>());
app.MapGet("/api/languages", () => Enum.GetNames<Language>());

// --- Generation endpoints. The request body is the schema.json document. ---
app.MapPost("/api/generate/sql/{provider}", async (string provider, HttpRequest request) =>
{
    if (!Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var target) || !Bengine.Constants.SchemaConstants.AllProviders.Contains(target))
    {
        return Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
    }

    return await RunAsync(request, schema =>
    {
        var validation = new DatabaseValidator().Validate(schema, target);
        var sql = SqlGeneratorFor(target).Generate(schema);
        return Results.Json(new { provider = target.ToString(), valid = validation.IsValid, validation.Messages, sql });
    });
});

app.MapPost("/api/generate/code/{language}", async (string language, HttpRequest request) =>
{
    if (!Enum.TryParse<Language>(language, ignoreCase: true, out var target))
    {
        return Results.BadRequest(new { error = $"Unknown language '{language}'." });
    }

    return await RunAsync(request, schema =>
        Results.Json(new { language = target.ToString(), code = CodeGeneratorFor(target).Generate(schema) }));
});

app.MapPost("/api/generate/migration/{provider}", async (string provider, HttpRequest request) =>
{
    if (!Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var target) || !Bengine.Constants.SchemaConstants.AllProviders.Contains(target))
    {
        return Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
    }

    return await RunAsync(request, schema =>
    {
        var migration = new MigrationGenerator(SqlGeneratorFor(target)).CreateInitial(schema);
        return Results.Json(new { migration.Name, migration.Up, migration.Down });
    });
});

app.MapPost("/api/validate/{provider}", async (string provider, HttpRequest request) =>
{
    if (!Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var target) || !Bengine.Constants.SchemaConstants.AllProviders.Contains(target))
    {
        return Results.BadRequest(new { error = $"Unknown provider '{provider}'." });
    }

    return await RunAsync(request, schema =>
    {
        var validation = new DatabaseValidator().Validate(schema, target);
        return Results.Json(new { valid = validation.IsValid, validation.Messages });
    });
});

// --- Import endpoint. Parses SQL DDL into a schema.json document. ---
app.MapPost("/api/import/sql", (ImportSqlRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Sql))
    {
        return Results.BadRequest(new { error = "Request body must contain SQL in the 'sql' field." });
    }

    DatabaseProvider? explicitProvider = null;
    if (!string.IsNullOrWhiteSpace(request.Dialect)
        && !request.Dialect.Equals("auto", StringComparison.OrdinalIgnoreCase))
    {
        if (!Enum.TryParse<DatabaseProvider>(request.Dialect, ignoreCase: true, out var parsed) || !Bengine.Constants.SchemaConstants.AllProviders.Contains(parsed))
        {
            return Results.BadRequest(new { error = $"Unknown dialect '{request.Dialect}'." });
        }

        explicitProvider = parsed;
    }

    SqlImportResult result;
    try
    {
        result = explicitProvider is { } provider
            ? SqlSchemaParser.Import(request.Sql, provider)
            : SqlSchemaParser.Import(request.Sql);
    }
    catch (SqlParseException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    // Serialize through the schema serializer so the document matches the exact
    // schema.json contract the designer consumes, then embed it verbatim.
    using var document = JsonDocument.Parse(SchemaSerializer.ToJson(result.Schema));
    return Results.Json(new
    {
        dialect = result.Provider.ToString(),
        detected = result.Detected,
        tableCount = result.Schema.Tables.Count,
        schema = document.RootElement.Clone(),
    });
});

// --- Flows: CRUD templates, generated APIs, and runs of them. ---
app.MapGet("/api/targets", () => ApiGenerators.All.Select(g => new
{
    language = g.Language.ToString(),
    framework = g.Framework.ToString(),
    tool = g.Tool,
    available = ProjectRunner.IsAvailable(g.Tool),
    providers = g.Providers.Select(p => p.ToString()),
}));

// The CRUD flows of one table of the posted schema, in schema.json form.
app.MapPost("/api/flows/crud/{table}", async (string table, string? schema, HttpRequest request) =>
    await RunAsync(request, document =>
    {
        var target = document.Tables.FirstOrDefault(t =>
            string.Equals(t.Name, table, StringComparison.OrdinalIgnoreCase)
            && (schema is null || string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase)));
        return target is null
            ? Results.NotFound(new { error = $"The schema has no table '{table}'." })
            : Results.Text(JsonSerializer.Serialize(new { flows = CrudFlows.For(target) }, SchemaSerializer.Options), "application/json");
    }));

// The generated API as a zip.
app.MapPost("/api/generate/api/{language}/{provider}", async (string language, string provider, HttpRequest request) =>
{
    if (Target(language, provider) is not ({ } generator, var database))
    {
        return Results.BadRequest(new { error = $"Unknown language '{language}' or database '{provider}'." });
    }

    return await RunAsync(request, schema =>
    {
        var validation = ApiGenerators.Validate(schema, generator, database);
        if (!validation.IsValid)
        {
            return Results.BadRequest(new { error = "The schema cannot be generated.", validation.Messages });
        }

        var project = generator.Generate(schema, database);
        return Results.File(ProjectRunner.Zip(project), "application/zip", $"{project.Name}-{generator.Language.ToString().ToLowerInvariant()}.zip");
    });
});

// Starts the generated API: { "schema": {…}, "database": { host, port, name, user, password } } (the database for all but SQLite).
app.MapPost("/api/runs/{language}/{provider}", async (string language, string provider, HttpRequest request, RunManager runs) =>
{
    if (Target(language, provider) is not ({ } generator, var database))
    {
        return Results.BadRequest(new { error = $"Unknown language '{language}' or database '{provider}'." });
    }

    DatabaseSchema schema;
    RunDatabase? connection;
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body);
        if (!body.RootElement.TryGetProperty("schema", out var document))
        {
            return Results.BadRequest(new { error = "The body needs the schema in 'schema'." });
        }

        schema = SchemaSerializer.FromJson(document.GetRawText());
        connection = body.RootElement.TryGetProperty("database", out var settings) && settings.ValueKind == JsonValueKind.Object
            ? settings.Deserialize<RunDatabase>(JsonSerializerOptions.Web)
            : null;
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
    {
        return Results.BadRequest(new { error = $"Invalid request: {ex.Message}" });
    }

    var validation = ApiGenerators.Validate(schema, generator, database);
    if (!validation.IsValid)
    {
        return Results.BadRequest(new { error = "The schema cannot be generated.", validation.Messages });
    }

    if (!ProjectRunner.IsAvailable(generator.Tool))
    {
        return Results.BadRequest(new { error = $"Running a {generator.Language} API needs '{generator.Tool}', which is not installed where Bengine.Api runs." });
    }

    var run = await runs.StartAsync(generator.Generate(schema, database), connection);
    return Results.Json(run.Snapshot(0), statusCode: 202);
});

app.MapGet("/api/runs/{id}", (string id, int? from, RunManager runs) =>
    runs.Find(id) is { } run ? Results.Json(run.Snapshot(from ?? 0)) : Results.NotFound(new { error = "No such run." }));

app.MapDelete("/api/runs/{id}", async (string id, RunManager runs) =>
{
    if (runs.Find(id) is not { } run)
    {
        return Results.NotFound(new { error = "No such run." });
    }

    await run.StopAsync();
    return Results.Json(run.Snapshot(int.MaxValue));
});

app.Run();
return;

static (IApiGenerator? Generator, DatabaseProvider Provider) Target(string language, string provider) =>
    Enum.TryParse<Language>(language, ignoreCase: true, out var lang)
    && Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var database)
    && ApiGenerators.For(lang) is { } generator
        ? (generator, database)
        : (null, default);

// --- helpers ---
static async Task<IResult> RunAsync(HttpRequest request, Func<DatabaseSchema, IResult> generate)
{
    string body;
    using (var reader = new StreamReader(request.Body))
    {
        body = await reader.ReadToEndAsync();
    }

    if (string.IsNullOrWhiteSpace(body))
    {
        return Results.BadRequest(new { error = "Request body must contain a schema.json document." });
    }

    DatabaseSchema schema;
    try
    {
        schema = SchemaSerializer.FromJson(body);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"Invalid schema.json: {ex.Message}" });
    }

    return generate(schema);
}

static ISqlGenerator SqlGeneratorFor(DatabaseProvider provider) => provider switch
{
    DatabaseProvider.PostgreSql => new PostgreSqlGenerator(),
    DatabaseProvider.SqlServer => new SqlServerGenerator(),
    DatabaseProvider.MySql => new MySqlGenerator(),
    DatabaseProvider.Sqlite => new SqliteGenerator(),
    DatabaseProvider.Oracle => new OracleGenerator(),
    _ => throw new ArgumentOutOfRangeException(nameof(provider)),
};

static ICodeGenerator CodeGeneratorFor(Language language) => language switch
{
    Language.CSharp => new CSharpGenerator(),
    Language.Go => new GoGenerator(),
    Language.Rust => new RustGenerator(),
    Language.TypeScript => new TypeScriptGenerator(),
    Language.Python => new PythonGenerator(),
    Language.Php => new PhpGenerator(),
    _ => throw new ArgumentOutOfRangeException(nameof(language)),
};

/// <summary>The body of a SQL import request: the SQL text and an optional dialect override ("auto" or empty to auto-detect).</summary>
/// <param name="Sql">The SQL DDL to parse.</param>
/// <param name="Dialect">An optional provider name to force the dialect; auto-detected when omitted.</param>
record ImportSqlRequest(string? Sql, string? Dialect);
