namespace Bengine.Generators.Api;

using System.Globalization;
using System.Text;
using Bengine.Enums;
using Bengine.Extensions;
using Bengine.Models.Flows;
using Bengine.Validation;

/// <summary>
/// Generates a plain PHP 8.2 API on PDO, with no framework and no Composer: a front
/// controller (<c>index.php</c>) that PHP's built-in server sends every request to,
/// and the classes under <c>src/</c> that run a schema's flows.
/// </summary>
public sealed class PhpApiGenerator : ApiGeneratorBase
{
    /// <inheritdoc />
    public override Language Language => Language.Php;

    /// <inheritdoc />
    public override ApiFramework Framework => ApiFramework.PlainPhp;

    /// <inheritdoc />
    public override string Tool => "php";

    /// <inheritdoc />
    /// <remarks>Not Oracle: PDO_OCI is rarely installed, and its <c>RETURNING … INTO</c> binding is unreliable.</remarks>
    public override IReadOnlyList<DatabaseProvider> Providers { get; } =
        [DatabaseProvider.PostgreSql, DatabaseProvider.SqlServer, DatabaseProvider.MySql, DatabaseProvider.Sqlite];

    /// <inheritdoc />
    protected override PlaceholderStyle PlaceholdersFor(DatabaseProvider provider) => PlaceholderStyle.Question;

    /// <inheritdoc />
    /// <remarks>PHP has nothing to build: setup checks the syntax of every file (<c>php -l</c>), one at a time, as PHP 8.2 lints only one.</remarks>
    protected override IReadOnlyList<ProjectCommand> Setup(ApiPlan plan, string name) =>
        [.. Render(plan, name)
            .Where(f => f.Path.EndsWith(".php", StringComparison.Ordinal))
            .Select(f => new ProjectCommand { Program = "php", Arguments = ["-l", f.Path] })];

    /// <inheritdoc />
    protected override ProjectCommand Start(ApiPlan plan, string name) =>
        new() { Program = "php", Arguments = ["-S", "{host}:{port}", "index.php"] };

    /// <inheritdoc />
    protected override IEnumerable<ProjectFile> Render(ApiPlan plan, string name)
    {
        var ns = name.ToPascalCase();
        yield return File("index.php", Index(plan, ns));
        yield return File("src/Kind.php", KindFile.Replace("__NS__", ns));
        yield return File("src/Field.php", FieldFile.Replace("__NS__", ns));
        yield return File("src/Values.php", ValuesFile.Replace("__NS__", ns));
        yield return File("src/Errors.php", ErrorsFile.Replace("__NS__", ns));
        yield return File("src/Request.php", RequestFile.Replace("__NS__", ns));
        yield return File("src/Response.php", ResponseFile.Replace("__NS__", ns));
        yield return File("src/HttpError.php", HttpErrorFile.Replace("__NS__", ns));
        yield return File("src/Http.php", HttpFile.Replace("__NS__", ns));
        yield return File("src/Db.php", Db(plan, ns));
        yield return File("src/Models.php", Models(plan, ns));
        yield return File("src/Endpoints.php", Endpoints(plan, ns));
    }

    private static ProjectFile File(string path, string content) => new() { Path = path, Content = content };

    private static string Header(string ns) => $"""
        <?php

        declare(strict_types=1);

        namespace {ns};


        """;

    private static string Index(ApiPlan plan, string ns)
    {
        var text = new StringBuilder();
        text.AppendLine("<?php").AppendLine();
        text.AppendLine("declare(strict_types=1);").AppendLine();
        text.AppendLine("/*");
        text.AppendLine($" * The front controller of the {Comment(plan.Name)} API: every request comes here.");
        text.AppendLine(" *");
        text.AppendLine(" *     php -S 127.0.0.1:8080 index.php");
        text.AppendLine(" */").AppendLine();
        text.AppendLine($"namespace {ns};").AppendLine();
        text.AppendLine("ini_set('display_errors', '0');");
        text.AppendLine("ini_set('log_errors', '1');").AppendLine();
        text.AppendLine("spl_autoload_register(static function (string $class): void {");
        text.AppendLine("    $prefix = __NAMESPACE__ . '\\\\';");
        text.AppendLine("    if (str_starts_with($class, $prefix)) {");
        text.AppendLine("        require __DIR__ . '/src/' . substr($class, strlen($prefix)) . '.php';");
        text.AppendLine("    }");
        text.AppendLine("});").AppendLine();
        text.AppendLine("// A warning or a notice stops the request (500) rather than slip into an answer.");
        text.AppendLine("set_error_handler(static function (int $severity, string $message, string $file, int $line): bool {");
        text.AppendLine("    if ((error_reporting() & $severity) === 0 || ($severity & (E_DEPRECATED | E_USER_DEPRECATED)) !== 0) {");
        text.AppendLine("        return false;");
        text.AppendLine("    }").AppendLine();
        text.AppendLine("    throw new \\ErrorException($message, 0, $severity, $file, $line);");
        text.AppendLine("});").AppendLine();
        text.AppendLine("Http::serve(Request::fromGlobals(), [");
        text.AppendLine("    ['GET', '/health', static fn (Request $request): Response => new Response(200, ['status' => 'ok'])],");
        foreach (var endpoint in plan.Endpoints)
        {
            text.AppendLine($"    [{Lit(endpoint.Method.ToString().ToUpperInvariant())}, {Lit(endpoint.Route)}, Endpoints::{HandlerName(endpoint)}(...)],");
        }

        text.AppendLine("]);");
        return text.ToString();
    }

    private static string Db(ApiPlan plan, string ns)
    {
        var p = plan.Provider;
        var database = p switch
        {
            DatabaseProvider.PostgreSql => "PostgreSQL",
            DatabaseProvider.SqlServer => "SQL Server",
            DatabaseProvider.MySql => "MySQL",
            _ => "SQLite",
        };

        var dsn = p switch
        {
            DatabaseProvider.PostgreSql => """
                return sprintf(
                            'pgsql:host=%s;port=%s;dbname=%s',
                            self::env('DB_HOST', 'localhost'),
                            self::env('DB_PORT', '5432'),
                            self::env('DB_NAME', 'postgres'),
                        );
                """,
            DatabaseProvider.SqlServer => """
                return sprintf(
                            'sqlsrv:Server=%s,%s;Database=%s;TrustServerCertificate=1',
                            self::env('DB_HOST', 'localhost'),
                            self::env('DB_PORT', '1433'),
                            self::env('DB_NAME', 'master'),
                        );
                """,
            DatabaseProvider.MySql => """
                // To PDO "localhost" means the Unix socket; the API talks TCP, as every Bengine API does.
                        $host = self::env('DB_HOST', 'localhost');
                        $dsn = sprintf(
                            'mysql:host=%s;port=%s;charset=utf8mb4',
                            $host === 'localhost' ? '127.0.0.1' : $host,
                            self::env('DB_PORT', '3306'),
                        );
                        $name = self::env('DB_NAME', '');

                        return $name === '' ? $dsn : $dsn . ';dbname=' . $name;
                """,
            _ => "return 'sqlite:' . self::env('DB_PATH', 'app.db');",
        };

        var open = p switch
        {
            DatabaseProvider.PostgreSql => """
                return new PDO(self::dsn(), self::env('DB_USER', 'postgres'), self::env('DB_PASSWORD', ''), [
                            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
                            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_NUM,
                        ]);
                """,
            DatabaseProvider.SqlServer => """
                return new PDO(self::dsn(), self::env('DB_USER', 'sa'), self::env('DB_PASSWORD', ''), [
                            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
                            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_NUM,
                        ]);
                """,
            DatabaseProvider.MySql => """
                return new PDO(self::dsn(), self::env('DB_USER', 'root'), self::env('DB_PASSWORD', ''), [
                            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
                            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_NUM,
                            PDO::ATTR_EMULATE_PREPARES => false,
                            // An update that changes nothing still matched its row: count it, so it is not a 404.
                            (PHP_VERSION_ID >= 80400 ? \Pdo\Mysql::ATTR_FOUND_ROWS : PDO::MYSQL_ATTR_FOUND_ROWS) => true,
                        ]);
                """,
            _ => """
                $pdo = new PDO(self::dsn(), null, null, [
                            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
                            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_NUM,
                            PDO::ATTR_TIMEOUT => 5,
                        ]);
                        $pdo->exec('PRAGMA foreign_keys = ON');

                        return $pdo;
                """,
        };

        var conflict = p == DatabaseProvider.MySql
            ? """
                str_starts_with((string) ($exception->errorInfo[0] ?? $exception->getCode()), '23')
                            || in_array($exception->errorInfo[1] ?? null, [1364], true);
                """
            : "str_starts_with((string) ($exception->errorInfo[0] ?? $exception->getCode()), '23');";

        var page = plan.Paging == ApiPaging.OffsetFetch
            ? "\" OFFSET {$offset} ROWS FETCH NEXT {$limit} ROWS ONLY\""
            : "\" LIMIT {$limit} OFFSET {$offset}\"";

        // SQL Server binds binary values (even NULL) as binary only when told to.
        var binaryFirst = p == DatabaseProvider.SqlServer
            ? """
                if ($field->kind === Kind::Binary) {
                            $statement->bindParam($position, $value, PDO::PARAM_LOB, 0, PDO::SQLSRV_ENCODING_BINARY);

                            return;
                        }
                """ + "\n\n        "
            : string.Empty;
        var boolean = p == DatabaseProvider.PostgreSql
            ? "$statement->bindValue($position, $value ? 'true' : 'false')"
            : "$statement->bindValue($position, $value ? 1 : 0, PDO::PARAM_INT)";
        var separator = p == DatabaseProvider.SqlServer ? "'T'" : "' '";
        var offset = p switch
        {
            DatabaseProvider.MySql => "Values::stamp($value->setTimezone(Values::utc()), ' ')",
            _ => $"Values::stamp($value, {separator}, true)",
        };

        var schema = string.Concat(plan.SchemaStatements.Select(s => "\n        " + SqlLiteral(s, "        ") + ","));
        var text = new StringBuilder(Header(ns));
        text.Append($$"""
            use PDO;
            use PDOException;
            use PDOStatement;

            /** Opens the connection to the database ({{database}}) and runs statements on it. */
            final class Db
            {
                /** The statements that create the schema, in order. */
                private const SCHEMA = [{{schema}}
                ];

                /** A query that fails until the schema exists. */
                private const PROBE = {{Lit(plan.SchemaProbe)}};

                private static ?PDO $connection = null;

                /** Gets the request's connection, opening it the first time. */
                public static function connection(): PDO
                {
                    return self::$connection ??= self::open();
                }

                /**
                 * Prepares and runs a statement, binding each parameter as its field's kind.
                 *
                 * @param list<array{Field, mixed}> $parameters
                 */
                public static function run(string $sql, array $parameters = []): PDOStatement
                {
                    $statement = self::connection()->prepare($sql);
                    foreach ($parameters as $index => [$field, $value]) {
                        self::bind($statement, $index + 1, $field, $value);
                    }

                    $statement->execute();

                    return $statement;
                }

                /** Limits a query to a page. */
                public static function page(int $limit, int $offset): string
                {
                    return {{page}};
                }

                /** Tells whether the database refused a change for a constraint (a duplicate, a missing reference, a NULL). */
                public static function isConflict(PDOException $exception): bool
                {
                    return {{conflict}}
                }

                /**
                 * Creates the schema when its first table is missing, unless DB_INIT is 0.
                 *
                 * PHP keeps nothing between requests, so a marker file remembers the server
                 * process that last made sure of the schema: each process checks once.
                 */
                public static function initialize(): void
                {
                    if (self::env('DB_INIT', '1') === '0') {
                        return;
                    }

                    $marker = sys_get_temp_dir() . DIRECTORY_SEPARATOR . 'bengine-' . sha1(__DIR__ . "\n" . self::dsn()) . '.init';
                    $process = (string) getmypid();
                    if (@file_get_contents($marker) === $process) {
                        return;
                    }

                    $lock = @fopen($marker, 'c+');
                    if ($lock === false) {
                        self::createSchema();

                        return;
                    }

                    try {
                        flock($lock, LOCK_EX);
                        if (stream_get_contents($lock) !== $process) {
                            self::createSchema();
                            ftruncate($lock, 0);
                            rewind($lock);
                            fwrite($lock, $process);
                        }
                    } finally {
                        flock($lock, LOCK_UN);
                        fclose($lock);
                    }
                }

                private static function createSchema(): void
                {
                    $pdo = self::connection();
                    try {
                        $pdo->query(self::PROBE)->closeCursor();

                        return;
                    } catch (PDOException) {
                        // The first table is missing: create the schema.
                    }

                    foreach (self::SCHEMA as $statement) {
                        $pdo->exec($statement);
                    }
                }

                private static function dsn(): string
                {
                    {{dsn}}
                }

                private static function open(): PDO
                {
                    {{open}}
                }

                private static function bind(PDOStatement $statement, int $position, Field $field, mixed $value): void
                {
                    {{binaryFirst}}if ($value === null) {
                        $statement->bindValue($position, null, PDO::PARAM_NULL);

                        return;
                    }

                    match ($field->kind) {
                        Kind::Integer => $statement->bindValue($position, $value, PDO::PARAM_INT),
                        Kind::Boolean => {{boolean}},
                        Kind::Binary => $statement->bindValue($position, $value, PDO::PARAM_LOB),
                        Kind::Date => $statement->bindValue($position, $value->format('Y-m-d')),
                        Kind::DateTime => $statement->bindValue($position, Values::stamp($value, {{separator}})),
                        Kind::DateTimeOffset => $statement->bindValue($position, {{offset}}),
                        default => $statement->bindValue($position, (string) $value),
                    };
                }

                private static function env(string $name, string $fallback): string
                {
                    $value = getenv($name);

                    return is_string($value) && $value !== '' ? $value : $fallback;
                }
            }

            """);
        return text.ToString();
    }

    private static string Models(ApiPlan plan, string ns)
    {
        var text = new StringBuilder(Header(ns));
        text.AppendLine("/** The tables the endpoints use: each one's columns, by name, in select-list order. */");
        text.AppendLine("final class Models");
        text.AppendLine("{");
        var first = true;
        foreach (var entity in plan.Entities)
        {
            if (!first)
            {
                text.AppendLine();
            }

            first = false;
            text.AppendLine("    /**");
            text.AppendLine($"     * The columns of {Comment(entity.Table.Name)}, as requests read and write them.");
            text.AppendLine("     *");
            text.AppendLine("     * @return array<string, Field>");
            text.AppendLine("     */");
            text.AppendLine($"    public static function {ModelName(entity)}(): array");
            text.AppendLine("    {");
            text.AppendLine("        static $fields = null;").AppendLine();
            text.AppendLine("        return $fields ??= Field::byName(");
            foreach (var field in entity.Fields)
            {
                text.AppendLine($"            {FieldDefinition(field)},");
            }

            text.AppendLine("        );");
            text.AppendLine("    }");
        }

        text.AppendLine("}");
        return text.ToString();
    }

    private static string Endpoints(ApiPlan plan, string ns)
    {
        var text = new StringBuilder(Header(ns));
        text.AppendLine("/** The schema's flows, one handler each. */");
        text.AppendLine("final class Endpoints");
        text.AppendLine("{");
        var first = true;
        foreach (var endpoint in plan.Endpoints)
        {
            if (!first)
            {
                text.AppendLine();
            }

            first = false;
            Handler(text, endpoint);
        }

        text.AppendLine("}");
        return text.ToString();
    }

    private static void Handler(StringBuilder text, ApiEndpoint endpoint)
    {
        static string FieldRef(ApiField field) => $"$fields[{Lit(field.Name)}]";
        static string Fields(IEnumerable<ApiField> fields) => "[" + string.Join(", ", fields.Select(FieldRef)) + "]";

        // Every statement uses '?' placeholders, so a WHERE written now holds whatever comes before it.
        static string Where(IEnumerable<ApiCondition> match) => string.Join(" AND ", match.Select(c => c.Field.Quoted + " = ?"));

        var reads = endpoint.Kind is FlowStepKind.Insert or FlowStepKind.Update || endpoint.Inputs.Any(i => i.Value.Source == FlowValueSource.Body);
        text.AppendLine($"    /** {Comment(endpoint.Flow.Name)}: {endpoint.Method.ToString().ToUpperInvariant()} {Comment(endpoint.Route)} */");
        text.AppendLine($"    public static function {HandlerName(endpoint)}(Request $request): Response");
        text.AppendLine("    {");
        text.AppendLine($"        $fields = Models::{ModelName(endpoint.Entity)}();");
        text.AppendLine("        $errors = new Errors();");
        if (reads)
        {
            text.AppendLine("        $body = $request->body();");
        }

        var inputs = new Dictionary<FlowValue, string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in endpoint.Inputs)
        {
            var variable = Variable(input.Value, taken);
            inputs[input.Value] = variable;
            var name = Lit(input.Value.Name);
            var reader = input.Value.Source switch
            {
                FlowValueSource.Route => $"$request->route({name}, {FieldRef(input.Field)}, $errors)",
                FlowValueSource.Query => $"$request->query({name}, {FieldRef(input.Field)}, $errors)",
                _ => $"Http::bodyValue($body, {name}, {FieldRef(input.Field)}, $errors)",
            };
            text.AppendLine($"        {variable} = {reader};");
        }

        string Parameters(ApiStatement statement) =>
            "[" + string.Join(", ", statement.Parameters.Select(p => $"[{FieldRef(p.Field)}, {(p.Value is null ? "null" : inputs.GetValueOrDefault(p.Value, "null"))}]")) + "]";

        var status = endpoint.Status.ToString(CultureInfo.InvariantCulture);
        switch (endpoint.Kind)
        {
            case FlowStepKind.List:
                var list = endpoint.List!;
                text.AppendLine($"        $filters = {Fields(list.Filters)};");
                text.AppendLine($"        $sorts = {Fields(list.Sorts)};");
                text.AppendLine($"        $page = $request->number('page', 1, {int.MaxValue}, $errors);");
                text.AppendLine($"        $size = $request->number('pageSize', {list.PageSize}, {FlowValidator.MaxPageSize}, $errors);");
                text.AppendLine("        $where = [];");
                text.AppendLine("        $parameters = [];");
                text.AppendLine("        foreach ($filters as $filter) {");
                text.AppendLine("            if ($request->has($filter->name)) {");
                text.AppendLine("                $where[] = $filter->column . ' = ?';");
                text.AppendLine("                $parameters[] = [$filter, $request->query($filter->name, $filter, $errors)];");
                text.AppendLine("            }");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        $order = $request->order($sorts, {Lit(list.DefaultOrder)}, $errors);");
                Errors(text);
                text.AppendLine($"        $sql = {Lit(list.Select)}");
                text.AppendLine("            . ($where === [] ? '' : ' WHERE ' . implode(' AND ', $where))");
                text.AppendLine("            . ' ORDER BY ' . $order");
                text.AppendLine("            . Db::page($size + 1, ($page - 1) * $size);");
                text.AppendLine("        $statement = Db::run($sql, $parameters);");
                text.AppendLine("        $items = [];");
                text.AppendLine("        while (count($items) <= $size && ($row = $statement->fetch()) !== false) {");
                text.AppendLine("            $items[] = Values::row($fields, $row);");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine("        $hasMore = count($items) > $size;");
                text.AppendLine("        if ($hasMore) {");
                text.AppendLine("            array_pop($items);");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        return new Response({status}, ['items' => $items, 'page' => $page, 'pageSize' => $size, 'hasMore' => $hasMore]);");
                break;

            case FlowStepKind.Find:
                Errors(text);
                text.AppendLine($"        $row = Db::run({Lit(endpoint.Find!.Sql)}, {Parameters(endpoint.Find)})->fetch();");
                text.AppendLine();
                text.AppendLine($"        return $row === false ? Http::notFound() : new Response({status}, Values::row($fields, $row));");
                break;

            case FlowStepKind.Delete:
                Errors(text);
                text.AppendLine($"        $deleted = Db::run({Lit(endpoint.Delete!.Sql)}, {Parameters(endpoint.Delete)})->rowCount();");
                text.AppendLine();
                text.AppendLine($"        return $deleted > 0 ? new Response({status}) : Http::notFound();");
                break;

            case FlowStepKind.Update:
                text.AppendLine($"        $values = Http::read($body, {Fields(endpoint.Body)}, {Fields(endpoint.Validate)}, $errors);");
                Errors(text);
                text.AppendLine("        if ($values === []) {");
                text.AppendLine($"            return Http::bad({Lit("The body has none of the fields this update writes: " + string.Join(", ", endpoint.Body.Select(f => f.Name)) + ".")});");
                text.AppendLine("        }");
                text.AppendLine();
                var match = string.Join(", ", endpoint.Match.Select(c => $"[{FieldRef(c.Field)}, {inputs[c.Value]}]"));
                text.AppendLine($"        $sql = {Lit(endpoint.UpdatePrefix!)} . Http::assignments($values) . {Lit(" WHERE " + Where(endpoint.Match))};");
                text.AppendLine($"        if (Db::run($sql, [...$values, {match}])->rowCount() === 0) {{");
                text.AppendLine("            return Http::notFound();");
                text.AppendLine("        }");
                text.AppendLine();
                text.AppendLine($"        $row = Db::run({Lit(endpoint.Find!.Sql)}, {Parameters(endpoint.Find)})->fetch();");
                text.AppendLine();
                text.AppendLine($"        return $row === false ? Http::notFound() : new Response({status}, Values::row($fields, $row));");
                break;

            case FlowStepKind.Insert:
                var insert = endpoint.Insert!;
                text.AppendLine($"        $values = Http::read($body, {Fields(endpoint.Body)}, {Fields(endpoint.Validate)}, $errors);");
                Errors(text);
                text.AppendLine($"        $sql = {Lit(insert.Into)}");
                text.AppendLine("            . ($values === []");
                text.AppendLine($"                ? {Lit(insert.Output + insert.Empty)}");
                var columns = $"                : ' (' . Http::columns($values) . {Lit(")" + insert.Output + " VALUES (")} . Http::placeholders($values) . ')')";
                text.AppendLine(insert.Returning.Length > 0 ? columns : columns + ";");
                if (insert.Returning.Length > 0)
                {
                    text.AppendLine($"            . {Lit(insert.Returning)};");
                }

                switch (insert.Mode)
                {
                    case ApiInsertMode.Returning:
                        text.AppendLine("        $statement = Db::run($sql, $values);");
                        text.AppendLine("        $row = $statement->fetch();");
                        text.AppendLine("        $statement->closeCursor();");
                        break;

                    case ApiInsertMode.Echo:
                        text.AppendLine("        Db::run($sql, $values);");
                        text.AppendLine();
                        text.AppendLine($"        return new Response({status}, Http::given($values));");
                        break;

                    case ApiInsertMode.LastInsertId:
                        text.AppendLine("        Db::run($sql, $values);");
                        text.AppendLine($"        $row = Db::run({Lit(insert.ReadBack!.Sql)}, {Parameters(insert.ReadBack)})->fetch();");
                        break;

                    case ApiInsertMode.ByKey:
                        var key = "[" + string.Join(", ", insert.ReadBack!.Parameters.Select(p => $"[{FieldRef(p.Field)}, Http::valueOf($values, {Lit(p.Field.Name)})]")) + "]";
                        text.AppendLine("        Db::run($sql, $values);");
                        text.AppendLine($"        $row = Db::run({Lit(insert.ReadBack.Sql)}, {key})->fetch();");
                        break;

                    default:
                        throw new NotSupportedException($"The PHP API does not read an insert back by {insert.Mode}.");
                }

                if (insert.Mode != ApiInsertMode.Echo)
                {
                    text.AppendLine();
                    text.AppendLine($"        return new Response({status}, $row === false ? Http::given($values) : Values::row($fields, $row));");
                }

                break;
        }

        text.AppendLine("    }");
    }

    private static void Errors(StringBuilder text)
    {
        text.AppendLine("        if ($errors->any()) {");
        text.AppendLine("            return $errors->response();");
        text.AppendLine("        }");
        text.AppendLine();
    }

    // A variable per request value: its source and name ($route_id, $body_user_id), unique in the handler.
    private static string Variable(FlowValue value, HashSet<string> taken)
    {
        var name = "$" + value.Source.ToString().ToLowerInvariant() + "_"
            + new string([.. value.Name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
        var candidate = name;
        for (var i = 2; !taken.Add(candidate); i++)
        {
            candidate = name + "_" + i.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    // PHP takes any keyword as a method name but 'class', which reads as Type::class.
    private static string HandlerName(ApiEndpoint endpoint) =>
        string.Equals(endpoint.Handler, "class", StringComparison.OrdinalIgnoreCase) ? endpoint.Handler + "_flow" : endpoint.Handler;

    private static string ModelName(ApiEntity entity)
    {
        var name = char.ToLowerInvariant(entity.TypeName[0]) + entity.TypeName[1..];
        return string.Equals(name, "class", StringComparison.OrdinalIgnoreCase) ? name + "Table" : name;
    }

    private static string FieldDefinition(ApiField field)
    {
        var arguments = new List<string> { Lit(field.Name), Lit(field.Quoted), "Kind::" + field.Kind };
        if (field.Nullable)
        {
            arguments.Add("nullable: true");
        }

        if (field.Required)
        {
            arguments.Add("required: true");
        }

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
            arguments.Add($"maxLength: {max}");
        }

        if (validation.String is { } text)
        {
            if (text.MinLength is { } min)
            {
                arguments.Add($"minLength: {min}");
            }

            if (text.Pattern is { } pattern)
            {
                arguments.Add($"pattern: {Lit(Regex(pattern))}");
            }

            if (!text.AllowEmpty)
            {
                arguments.Add("allowEmpty: false");
            }
        }

        if (validation.Numeric is { } numeric)
        {
            if (numeric.MinValue is { } min)
            {
                arguments.Add($"min: {min.ToString(CultureInfo.InvariantCulture)}");
            }

            if (numeric.MaxValue is { } most)
            {
                arguments.Add($"max: {most.ToString(CultureInfo.InvariantCulture)}");
            }

            if (!numeric.AllowNegative)
            {
                arguments.Add("allowNegative: false");
            }
        }

        if (validation.Date is { } date)
        {
            if (date.MinValue is { } earliest)
            {
                arguments.Add($"earliest: {Lit(earliest.ToString("O", CultureInfo.InvariantCulture))}");
            }

            if (date.MaxValue is { } latest)
            {
                arguments.Add($"latest: {Lit(latest.ToString("O", CultureInfo.InvariantCulture))}");
            }

            if (!date.AllowFuture)
            {
                arguments.Add("allowFuture: false");
            }

            if (!date.AllowPast)
            {
                arguments.Add("allowPast: false");
            }
        }

        return $"new Field({string.Join(", ", arguments)})";
    }

    // Wraps a pattern in '/' delimiters for preg_match, escaping each '/' that is not escaped already.
    private static string Regex(string pattern)
    {
        var text = new StringBuilder("/");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                text.Append(c).Append(pattern[++i]);
            }
            else
            {
                text.Append(c == '/' ? "\\/" : c.ToString());
            }
        }

        return text.Append("/u").ToString();
    }

    private static string Comment(string text) => text.Replace("*/", "* /", StringComparison.Ordinal);

    // A statement of several lines as a nowdoc, indented with the code; a one-line one as a string.
    private static string SqlLiteral(string sql, string indent)
    {
        var lines = sql.Split('\n');
        if (lines.Length == 1 || sql.Contains('\r') || lines.Any(l => l.TrimStart().StartsWith("SQL", StringComparison.Ordinal)))
        {
            return Lit(sql);
        }

        var text = new StringBuilder("<<<'SQL'\n");
        foreach (var line in lines)
        {
            text.Append(indent).Append(line).Append('\n');
        }

        return text.Append(indent).Append("SQL").ToString();
    }

    /// <summary>Writes a PHP single-quoted string literal.</summary>
    private static string Lit(string value)
    {
        var text = new StringBuilder("'");
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\'')
            {
                text.Append("\\'");
            }
            else if (c == '\\' && (i + 1 == value.Length || value[i + 1] is '\\' or '\''))
            {
                // Only a backslash before another, before a quote, or at the end needs doubling.
                text.Append("\\\\");
            }
            else
            {
                text.Append(c);
            }
        }

        return text.Append('\'').ToString();
    }

    private const string KindFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        /** How a value travels in JSON: the contract every Bengine API keeps, whatever its language. */
        enum Kind
        {
            case String;
            case Integer;
            case Decimal;
            case Float;
            case Boolean;
            case Date;
            case Time;
            case DateTime;
            case DateTimeOffset;
            case Uuid;
            case Binary;
            case Json;

            /** Says what a value of the kind looks like, for an error message. */
            public function describe(): string
            {
                return match ($this) {
                    self::String => 'a string',
                    self::Integer => 'an integer',
                    self::Decimal, self::Float => 'a number',
                    self::Boolean => 'true or false',
                    self::Date => 'a date (YYYY-MM-DD)',
                    self::Time => 'a time (HH:MM:SS)',
                    self::DateTime => 'a timestamp (YYYY-MM-DDTHH:MM:SS)',
                    self::DateTimeOffset => 'a timestamp with an offset (YYYY-MM-DDTHH:MM:SS+HH:MM)',
                    self::Uuid => 'a UUID',
                    self::Binary => 'base64',
                    self::Json => 'JSON',
                };
            }
        }

        """;

    private const string FieldFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        /**
         * A column a request reads or writes, and the rules its value follows.
         *
         * $name is the JSON key and the query parameter; $column is the name quoted for SQL.
         */
        final readonly class Field
        {
            public function __construct(
                public string $name,
                public string $column,
                public Kind $kind,
                public bool $nullable = false,
                public bool $required = false,
                public ?int $maxLength = null,
                public ?int $minLength = null,
                public ?string $pattern = null,
                public bool $allowEmpty = true,
                public int|float|null $min = null,
                public int|float|null $max = null,
                public bool $allowNegative = true,
                public ?string $earliest = null,
                public ?string $latest = null,
                public bool $allowFuture = true,
                public bool $allowPast = true,
            ) {
            }

            /**
             * Keys fields by name, in order; a field given twice keeps its first place.
             *
             * @return array<string, Field>
             */
            public static function byName(Field ...$fields): array
            {
                $named = [];
                foreach ($fields as $field) {
                    $named[$field->name] ??= $field;
                }

                return $named;
            }
        }

        """;

    private const string ValuesFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        use DateTimeImmutable;
        use DateTimeInterface;
        use DateTimeZone;
        use stdClass;

        /** Converts values between JSON, request text, the database, and the answer. */
        final class Values
        {
            /** How every answer is encoded. */
            public const JSON = JSON_THROW_ON_ERROR | JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE
                | JSON_PRESERVE_ZERO_FRACTION | JSON_INVALID_UTF8_SUBSTITUTE;

            /**
             * Converts a body value (not null) to its field's kind: the value a statement binds.
             *
             * @return mixed The value, or null when it is not of the kind.
             */
            public static function fromJson(mixed $value, Kind $kind): mixed
            {
                return match ($kind) {
                    Kind::Json => json_encode($value, self::JSON),
                    Kind::Integer => is_int($value) ? $value : null,
                    Kind::Decimal => is_int($value) || is_float($value) ? $value : null,
                    Kind::Float => is_int($value) || is_float($value) ? (float) $value : null,
                    Kind::Boolean => is_bool($value) ? $value : null,
                    default => is_string($value) ? self::fromText($value, $kind) : null,
                };
            }

            /**
             * Converts text (a route or query parameter, a body string) to its field's kind.
             *
             * @return mixed The value, or null when the text is not of the kind.
             */
            public static function fromText(string $text, Kind $kind): mixed
            {
                return match ($kind) {
                    Kind::String, Kind::Json => $text,
                    Kind::Integer => self::integer($text),
                    Kind::Decimal => self::decimal($text),
                    Kind::Float => is_float($number = filter_var($text, FILTER_VALIDATE_FLOAT)) ? $number : null,
                    Kind::Boolean => match ($text) {
                        'true', '1' => true,
                        'false', '0' => false,
                        default => null,
                    },
                    Kind::Date => self::date($text),
                    Kind::Time => self::time($text),
                    Kind::DateTime => self::timestamp($text, false),
                    Kind::DateTimeOffset => self::timestamp($text, true),
                    Kind::Uuid => self::uuid($text),
                    Kind::Binary => is_string($bytes = base64_decode($text, true)) ? $bytes : null,
                };
            }

            /** Converts a value the database gave, or one a request gave, to its JSON form. */
            public static function toJson(Kind $kind, mixed $value): mixed
            {
                if (is_resource($value)) {
                    $value = stream_get_contents($value); // PostgreSQL's bytea comes as a stream
                }

                if ($value === null) {
                    return null;
                }

                return match ($kind) {
                    Kind::String => (string) $value,
                    Kind::Integer => (int) $value,
                    Kind::Decimal, Kind::Float => (float) $value,
                    Kind::Boolean => self::flag($value),
                    Kind::Date => self::moment($value)->format('Y-m-d'),
                    Kind::Time => self::clock($value),
                    Kind::DateTime => self::stamp(self::moment($value)),
                    Kind::DateTimeOffset => self::stamp(self::moment($value), offset: true),
                    Kind::Uuid => strtolower((string) $value),
                    Kind::Binary => base64_encode((string) $value),
                    Kind::Json => json_decode((string) $value, false, 512, JSON_THROW_ON_ERROR),
                };
            }

            /**
             * Reads a row, selected in its fields' order, into an object keyed by column name.
             *
             * @param array<string, Field> $fields
             * @param list<mixed> $row
             */
            public static function row(array $fields, array $row): stdClass
            {
                $item = [];
                foreach (array_values($fields) as $index => $field) {
                    $item[$field->name] = self::toJson($field->kind, $row[$index] ?? null);
                }

                return (object) $item;
            }

            /** Checks a value against its field's rules, adding what is wrong to the errors. */
            public static function check(Field $field, mixed $value, Errors $errors): void
            {
                match ($field->kind) {
                    Kind::String => self::checkText($field, $value, $errors),
                    Kind::Integer, Kind::Decimal, Kind::Float => self::checkNumber($field, (float) $value, $errors),
                    Kind::Date, Kind::DateTime, Kind::DateTimeOffset => self::checkMoment($field, $value, $errors),
                    default => null,
                };
            }

            /** Writes a timestamp as ISO 8601, with its fraction only when it has one and its offset only when asked. */
            public static function stamp(DateTimeInterface $moment, string $separator = 'T', bool $offset = false): string
            {
                return $moment->format('Y-m-d') . $separator . $moment->format('H:i:s')
                    . self::fraction($moment->format('u'))
                    . ($offset ? $moment->format('P') : '');
            }

            /** Gets UTC: the zone of a timestamp without an offset. */
            public static function utc(): DateTimeZone
            {
                static $utc = null;

                return $utc ??= new DateTimeZone('UTC');
            }

            private static function checkText(Field $field, string $text, Errors $errors): void
            {
                $length = preg_match_all('/./su', $text);
                if ($length === false) {
                    $length = strlen($text);
                }

                if (!$field->allowEmpty && $text === '') {
                    $errors->add($field->name, 'cannot be empty.');
                }

                if ($field->minLength !== null && $length < $field->minLength) {
                    $errors->add($field->name, "is shorter than {$field->minLength} characters.");
                }

                if ($field->maxLength !== null && $length > $field->maxLength) {
                    $errors->add($field->name, "is longer than {$field->maxLength} characters.");
                }

                if ($field->pattern !== null && preg_match($field->pattern, $text) !== 1) {
                    $errors->add($field->name, 'does not have the expected format.');
                }
            }

            private static function checkNumber(Field $field, float $number, Errors $errors): void
            {
                if (!$field->allowNegative && $number < 0) {
                    $errors->add($field->name, 'cannot be negative.');
                }

                if ($field->min !== null && $number < $field->min) {
                    $errors->add($field->name, "is less than {$field->min}.");
                }

                if ($field->max !== null && $number > $field->max) {
                    $errors->add($field->name, "is more than {$field->max}.");
                }
            }

            private static function checkMoment(Field $field, DateTimeInterface $moment, Errors $errors): void
            {
                $now = new DateTimeImmutable('now', self::utc());
                if ($field->earliest !== null && $moment < new DateTimeImmutable($field->earliest)) {
                    $errors->add($field->name, "is before {$field->earliest}.");
                }

                if ($field->latest !== null && $moment > new DateTimeImmutable($field->latest)) {
                    $errors->add($field->name, "is after {$field->latest}.");
                }

                if (!$field->allowFuture && $moment > $now) {
                    $errors->add($field->name, 'cannot be in the future.');
                }

                if (!$field->allowPast && $moment < $now->modify('-1 minute')) {
                    $errors->add($field->name, 'cannot be in the past.');
                }
            }

            private static function integer(string $text): ?int
            {
                if (preg_match('/^\s*([+-]?)0*(\d+)\s*$/', $text, $match) !== 1) {
                    return null;
                }

                $value = filter_var($match[1] . $match[2], FILTER_VALIDATE_INT);

                return is_int($value) ? $value : null; // beyond 64 bits is not an integer
            }

            // A decimal stays text, so it reaches the database exactly as written.
            private static function decimal(string $text): ?string
            {
                if (preg_match('/^\s*([+-]?)(\d*)(?:\.(\d*))?\s*$/', $text, $match) !== 1 || $match[2] . ($match[3] ?? '') === '') {
                    return null;
                }

                $fraction = $match[3] ?? '';

                return ($match[1] === '-' ? '-' : '') . ($match[2] === '' ? '0' : $match[2]) . ($fraction === '' ? '' : '.' . $fraction);
            }

            private static function date(string $text): ?DateTimeImmutable
            {
                if (preg_match('/^(\d{4})-(\d{2})-(\d{2})$/', $text, $match) !== 1
                    || !checkdate((int) $match[2], (int) $match[3], (int) $match[1])) {
                    return null;
                }

                return new DateTimeImmutable($text, self::utc());
            }

            private static function time(string $text): ?string
            {
                if (preg_match('/^(\d{1,2}):(\d{2})(?::(\d{2})(?:\.(\d{1,7}))?)?$/', $text, $match, PREG_UNMATCHED_AS_NULL) !== 1
                    || (int) $match[1] > 23 || (int) $match[2] > 59 || (int) $match[3] > 59) {
                    return null;
                }

                return sprintf('%02d:%02d:%02d', $match[1], $match[2], $match[3] ?? 0) . self::fraction($match[4] ?? '');
            }

            // ISO 8601, the time and the offset optional; without an offset it is UTC. A DateTime keeps no offset: it is moved to UTC.
            private static function timestamp(string $text, bool $keepOffset): ?DateTimeImmutable
            {
                $pattern = '/^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,9}))?)?)?\s*(Z|[+-]\d{2}(?::?\d{2})?)?$/i';
                if (preg_match($pattern, $text, $match, PREG_UNMATCHED_AS_NULL) !== 1
                    || !checkdate((int) $match[2], (int) $match[3], (int) $match[1])
                    || (int) $match[4] > 23 || (int) $match[5] > 59 || (int) $match[6] > 59
                    || ($zone = self::zone($match[8])) === null) {
                    return null;
                }

                $moment = DateTimeImmutable::createFromFormat('!Y-m-d H:i:s.u', sprintf(
                    '%s-%s-%s %02d:%02d:%02d.%s',
                    $match[1],
                    $match[2],
                    $match[3],
                    $match[4] ?? 0,
                    $match[5] ?? 0,
                    $match[6] ?? 0,
                    str_pad(substr($match[7] ?? '', 0, 6), 6, '0'),
                ), $zone);
                if ($moment === false) {
                    return null;
                }

                return $keepOffset ? $moment : $moment->setTimezone(self::utc());
            }

            private static function zone(?string $offset): ?DateTimeZone
            {
                if ($offset === null || strtoupper($offset) === 'Z') {
                    return self::utc();
                }

                $digits = str_replace(':', '', substr($offset, 1));
                $hours = (int) substr($digits, 0, 2);
                $minutes = (int) substr($digits, 2);

                return $hours > 14 || $minutes > 59 ? null : new DateTimeZone(sprintf('%s%02d:%02d', $offset[0], $hours, $minutes));
            }

            private static function uuid(string $text): ?string
            {
                $inner = preg_match('/^[{(](.*)[})]$/s', $text, $match) === 1 ? $match[1] : $text;
                if (preg_match('/^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$/i', $inner) !== 1) {
                    return null;
                }

                $hex = strtolower(str_replace('-', '', $inner));

                return implode('-', [substr($hex, 0, 8), substr($hex, 8, 4), substr($hex, 12, 4), substr($hex, 16, 4), substr($hex, 20)]);
            }

            // SQLite and MySQL keep booleans as 0/1, SQL Server as '1'/'0', PostgreSQL as true/false.
            private static function flag(mixed $value): bool
            {
                if (is_bool($value)) {
                    return $value;
                }

                if (is_numeric($value)) {
                    return (float) $value !== 0.0;
                }

                return in_array(strtolower((string) $value), ['t', 'true'], true);
            }

            // SQLite keeps dates and timestamps as text ("YYYY-MM-DD HH:MM:SS"); without an offset they are UTC.
            private static function moment(mixed $value): DateTimeImmutable
            {
                return $value instanceof DateTimeInterface
                    ? DateTimeImmutable::createFromInterface($value)
                    : new DateTimeImmutable((string) $value, self::utc());
            }

            private static function clock(mixed $value): string
            {
                $text = (string) $value;
                if (preg_match('/^(\d{1,2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?/', $text, $match, PREG_UNMATCHED_AS_NULL) !== 1) {
                    return $text;
                }

                return sprintf('%02d:%02d:%02d', $match[1], $match[2], $match[3] ?? 0) . self::fraction(substr($match[4] ?? '', 0, 7));
            }

            private static function fraction(string $digits): string
            {
                $digits = rtrim($digits, '0');

                return $digits === '' ? '' : '.' . $digits;
            }
        }

        """;

    private const string ErrorsFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        /** What is wrong with a request, field by field. */
        final class Errors
        {
            /** @var array<string, list<string>> */
            private array $items = [];

            public function add(string $field, string $message): void
            {
                $this->items[$field][] = $message;
            }

            public function any(): bool
            {
                return $this->items !== [];
            }

            /** The 400 answer that lists them. */
            public function response(): Response
            {
                return new Response(400, ['error' => 'The request is not valid.', 'errors' => (object) $this->items]);
            }
        }

        """;

    private const string RequestFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        use JsonException;
        use stdClass;

        /** The request being answered: its route, query string, and body, read as fields' kinds. */
        final class Request
        {
            /** @var array<string, string> The matched route's parameters, by lower-cased name. */
            private array $routeValues = [];

            private ?stdClass $parsed = null;

            /**
             * @param array<string, list<string>> $query The query string's values, by lower-cased name.
             */
            public function __construct(
                public readonly string $method,
                public readonly string $path,
                private readonly array $query,
                private readonly string $content,
            ) {
            }

            /** Reads the request PHP is answering. */
            public static function fromGlobals(): self
            {
                $uri = explode('?', (string) ($_SERVER['REQUEST_URI'] ?? '/'), 2);
                $query = [];
                foreach (explode('&', $uri[1] ?? '') as $pair) {
                    if ($pair !== '') {
                        [$name, $value] = array_pad(explode('=', $pair, 2), 2, '');
                        $query[strtolower(urldecode($name))][] = urldecode($value);
                    }
                }

                return new self(
                    strtoupper((string) ($_SERVER['REQUEST_METHOD'] ?? 'GET')),
                    $uri[0],
                    $query,
                    (string) file_get_contents('php://input'),
                );
            }

            /**
             * Gets a copy that knows the parameters of the route it matched.
             *
             * @param array<string, string> $values By lower-cased name.
             */
            public function withRoute(array $values): self
            {
                $copy = clone $this;
                $copy->routeValues = $values;

                return $copy;
            }

            /** Reads a route parameter as the field's kind. */
            public function route(string $name, Field $field, Errors $errors): mixed
            {
                return self::parse($this->routeValues[strtolower($name)] ?? null, $name, $field, $errors);
            }

            /** Reads a query parameter as the field's kind. */
            public function query(string $name, Field $field, Errors $errors): mixed
            {
                return self::parse($this->text($name), $name, $field, $errors);
            }

            /** Tells whether the query string has a parameter. */
            public function has(string $name): bool
            {
                return isset($this->query[strtolower($name)]);
            }

            /** Reads a whole-number query parameter from 1 to a limit. */
            public function number(string $name, int $fallback, int $max, Errors $errors): int
            {
                $text = $this->text($name);
                if ($text === null) {
                    return $fallback;
                }

                $number = Values::fromText($text, Kind::Integer);
                if (is_int($number) && $number >= 1 && $number <= $max) {
                    return $number;
                }

                $errors->add($name, "must be a whole number from 1 to {$max}.");

                return $fallback;
            }

            /**
             * Reads ?sort=column (or -column) into an ORDER BY list that ends with the default order, so pages are stable.
             *
             * @param list<Field> $sorts
             */
            public function order(array $sorts, string $fallback, Errors $errors): string
            {
                $text = $this->text('sort');
                if ($text === null || $text === '') {
                    return $fallback;
                }

                $name = ltrim($text, '-');
                $field = null;
                foreach ($sorts as $sort) {
                    if ($sort->name === $name) {
                        $field = $sort;
                        break;
                    }
                }

                if ($field === null) {
                    $names = implode(', ', array_map(static fn (Field $sort): string => $sort->name, $sorts));
                    $errors->add('sort', $sorts === [] ? 'is not available.' : "can be one of: {$names}.");

                    return $fallback;
                }

                $rest = array_filter(explode(', ', $fallback), static fn (string $column): bool => $column !== $field->column);

                return implode(', ', [$field->column . ($text[0] === '-' ? ' DESC' : ' ASC'), ...$rest]);
            }

            /**
             * Reads the body, which must be a JSON object.
             *
             * @throws HttpError When it is not.
             */
            public function body(): stdClass
            {
                if ($this->parsed === null) {
                    try {
                        $value = json_decode($this->content, false, 512, JSON_THROW_ON_ERROR);
                    } catch (JsonException) {
                        throw new HttpError(Http::bad('The body is not JSON.'));
                    }

                    if (!$value instanceof stdClass) {
                        throw new HttpError(Http::bad('The body is a JSON object.'));
                    }

                    $this->parsed = $value;
                }

                return $this->parsed;
            }

            // A parameter given more than once reads as its values joined by ','.
            private function text(string $name): ?string
            {
                $values = $this->query[strtolower($name)] ?? null;

                return $values === null ? null : implode(',', $values);
            }

            private static function parse(?string $text, string $name, Field $field, Errors $errors): mixed
            {
                if ($text === null) {
                    $errors->add($name, 'is required.');

                    return null;
                }

                $value = Values::fromText($text, $field->kind);
                if ($value === null) {
                    $errors->add($name, 'must be ' . $field->kind->describe() . '.');
                }

                return $value;
            }
        }

        """;

    private const string ResponseFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        use JsonException;

        /** An answer: a status and a body written as JSON (none for 204 or a null body). */
        final readonly class Response
        {
            public function __construct(public int $status, public mixed $body = null)
            {
            }

            public function send(): void
            {
                $status = $this->status;
                $content = null;
                if ($status !== 204 && $this->body !== null) {
                    try {
                        $content = json_encode($this->body, Values::JSON);
                    } catch (JsonException $exception) {
                        error_log((string) $exception);
                        $status = 500;
                        $content = json_encode(['error' => 'The answer could not be written as JSON: ' . $exception->getMessage()]);
                    }
                }

                http_response_code($status);
                if ($content !== null) {
                    header('Content-Type: application/json; charset=utf-8');
                    echo $content;
                }
            }
        }

        """;

    private const string HttpErrorFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        use RuntimeException;

        /** Ends a request early with an answer (a body that is not a JSON object). */
        final class HttpError extends RuntimeException
        {
            public function __construct(public readonly Response $response)
            {
                parent::__construct("The request was answered with {$response->status}.");
            }
        }

        """;

    private const string HttpFile = """
        <?php

        declare(strict_types=1);

        namespace __NS__;

        use PDOException;
        use stdClass;
        use Throwable;

        /** Routes requests and reads and writes them the same way for every endpoint. */
        final class Http
        {
            /**
             * Answers a request with the handler of the route it matches: 409 when the database refuses
             * a change for a constraint, 500 for its other errors.
             *
             * @param list<array{string, string, callable(Request): Response}> $routes Method, route, handler.
             */
            public static function serve(Request $request, array $routes): void
            {
                try {
                    Db::initialize();
                    $response = self::dispatch($request, $routes);
                } catch (HttpError $error) {
                    $response = $error->response;
                } catch (PDOException $exception) {
                    $conflict = Db::isConflict($exception);
                    if (!$conflict) {
                        error_log((string) $exception);
                    }

                    $response = new Response($conflict ? 409 : 500, ['error' => $exception->getMessage()]);
                } catch (Throwable $exception) {
                    error_log((string) $exception);
                    $response = new Response(500, ['error' => 'The server failed to answer.']);
                }

                $response->send();
            }

            /**
             * Reads the body fields a step writes (those the body has) and checks the validated
             * ones: present when required, and within their rules.
             *
             * @param list<Field> $written
             * @param list<Field> $validated
             * @return list<array{Field, mixed}> Each written field the body has, with its value.
             */
            public static function read(stdClass $body, array $written, array $validated, Errors $errors): array
            {
                $checked = Field::byName(...$validated);
                $writes = Field::byName(...$written);
                $values = [];
                foreach (Field::byName(...$written, ...$validated) as $field) {
                    $name = $field->name;
                    if (!property_exists($body, $name)) {
                        if (isset($checked[$name]) && $field->required) {
                            $errors->add($name, 'is required.');
                        }

                        continue;
                    }

                    $json = $body->{$name};
                    if ($json === null) {
                        if (!$field->nullable) {
                            $errors->add($name, 'cannot be null.');
                        } elseif (isset($writes[$name])) {
                            $values[] = [$field, null];
                        }

                        continue;
                    }

                    $value = Values::fromJson($json, $field->kind);
                    if ($value === null) {
                        $errors->add($name, 'must be ' . $field->kind->describe() . '.');
                        continue;
                    }

                    if (isset($checked[$name])) {
                        Values::check($field, $value, $errors);
                    }

                    if (isset($writes[$name])) {
                        $values[] = [$field, $value];
                    }
                }

                return $values;
            }

            /** Reads one body field as the field's kind. */
            public static function bodyValue(stdClass $body, string $name, Field $field, Errors $errors): mixed
            {
                if (!property_exists($body, $name)) {
                    $errors->add($name, 'is required.');

                    return null;
                }

                $json = $body->{$name};
                $value = $json === null ? null : Values::fromJson($json, $field->kind);
                if ($json !== null && $value === null) {
                    $errors->add($name, 'must be ' . $field->kind->describe() . '.');
                }

                return $value;
            }

            /** @param list<array{Field, mixed}> $values */
            public static function columns(array $values): string
            {
                return implode(', ', array_map(static fn (array $value): string => $value[0]->column, $values));
            }

            /** @param list<array{Field, mixed}> $values */
            public static function placeholders(array $values): string
            {
                return implode(', ', array_fill(0, count($values), '?'));
            }

            /** @param list<array{Field, mixed}> $values */
            public static function assignments(array $values): string
            {
                return implode(', ', array_map(static fn (array $value): string => $value[0]->column . ' = ?', $values));
            }

            /** @param list<array{Field, mixed}> $values */
            public static function valueOf(array $values, string $name): mixed
            {
                foreach ($values as [$field, $value]) {
                    if ($field->name === $name) {
                        return $value;
                    }
                }

                return null;
            }

            /**
             * The row as the request gave it, for an insert the database cannot read back.
             *
             * @param list<array{Field, mixed}> $values
             */
            public static function given(array $values): stdClass
            {
                $row = [];
                foreach ($values as [$field, $value]) {
                    $row[$field->name] = Values::toJson($field->kind, $value);
                }

                return (object) $row;
            }

            public static function notFound(): Response
            {
                return new Response(404, ['error' => 'Not found.']);
            }

            public static function bad(string $message): Response
            {
                return new Response(400, ['error' => $message]);
            }

            /** @param list<array{string, string, callable(Request): Response}> $routes */
            private static function dispatch(Request $request, array $routes): Response
            {
                $path = array_map('rawurldecode', self::segments($request->path));
                $allowed = [];
                foreach ($routes as [$method, $route, $handler]) {
                    $values = self::match(self::segments($route), $path);
                    if ($values === null) {
                        continue;
                    }

                    if ($method !== $request->method) {
                        $allowed[] = $method;
                        continue;
                    }

                    return $handler($request->withRoute($values));
                }

                return $allowed === []
                    ? self::notFound()
                    : new Response(405, ['error' => "The route takes {$request->method} from none of its flows; it takes " . implode(', ', $allowed) . '.']);
            }

            /** @return list<string> */
            private static function segments(string $path): array
            {
                $path = trim($path, '/');

                return $path === '' ? [] : explode('/', $path);
            }

            /**
             * Matches a route's segments with a path's: literals case-insensitively, {parameters} by position.
             *
             * @param list<string> $route
             * @param list<string> $path
             * @return array<string, string>|null The parameters by lower-cased name, or null when the path is another route's.
             */
            private static function match(array $route, array $path): ?array
            {
                if (count($route) !== count($path)) {
                    return null;
                }

                $values = [];
                foreach ($route as $index => $segment) {
                    if (strlen($segment) > 2 && $segment[0] === '{' && str_ends_with($segment, '}')) {
                        $values[strtolower(substr($segment, 1, -1))] = $path[$index];
                    } elseif (strcasecmp($segment, $path[$index]) !== 0) {
                        return null;
                    }
                }

                return $values;
            }
        }

        """;
}
