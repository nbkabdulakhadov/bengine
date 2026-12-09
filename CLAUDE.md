# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

.NET 10 (`Bengine.slnx`) plus a React/Vite app in `designer/`. CI (`.github/workflows/ci.yml`) runs exactly these:

```bash
dotnet build Bengine.slnx
dotnet test Bengine.slnx                                   # both test projects
dotnet test tests/Bengine.Tests --filter "FullyQualifiedName~SqlSchemaParserTests"   # one class
dotnet test tests/Bengine.Tests --filter "FullyQualifiedName~SqlSchemaParserTests.Some_test_name"

dotnet run --project src/Bengine.Cli -- examples/shop.schema.json   # schema.json or .sql → DDL + models
dotnet run --project src/Bengine.Api                                # http://localhost:5099 (designer backend)
dotnet run --project src/Bengine.Studio                             # desktop app

cd designer && npm ci && npm run dev     # http://localhost:5173, proxies /api → :5099
cd designer && npm run build             # tsc --noEmit + vite build (this is the type-check)
cd designer && npm test                  # vitest run; one file: npx vitest run src/state/mapping.test.ts
```

Generated-API tests: `ApiRunTests` always generates, builds, runs, and checks the C# API on SQLite (and compiles it for the other databases); `BENGINE_TEST_API=go,python,rust,typescript,php` (or `all`) runs those languages too when their tool is on the `PATH`. Generated projects build in `$TMPDIR/bengine-api-tests/<language>-<database>`, kept between runs; `/tmp` is a RAM disk here and a Rust build fills it, so run them with `TMPDIR` on disk (e.g. `TMPDIR=~/.cache/bengine-tmp`). The server databases are only built (restore + compile/type-check/lint), not run.

Live-database tests are opt-in: they `return` early (pass) unless an env var holds `host;port;database;user;password` — `BENGINE_TEST_PG`, `BENGINE_TEST_MYSQL`, `BENGINE_TEST_MARIADB`, `BENGINE_TEST_MSSQL`, `BENGINE_TEST_ORACLE` (`host;port;service;admin;password`), `BENGINE_TEST_MONGO` (`host;port;authDatabase;user;password`); also `BENGINE_TEST_SSH`, `BENGINE_TEST_KEYRING=1`. SQLite tests always run. `BENGINE_SHOTS=<dir>` makes the Studio UI tests write PNG screenshots.

Releases: pushing a `studio-vX.Y.Z` tag runs `release-studio.yml` (self-contained Studio packages for Linux/Windows/macOS; packaging scripts in `deploy/studio`).

## Architecture

Bengine = "Backend Engine": schema-driven development. The schema is the heart of a project: its tables (a provider-independent, immutable **schema AST** — `src/Bengine/Models`, root `DatabaseSchema`) and its **flows** (the business logic), from which a complete backend API is generated and run in any supported language. It is not an ORM.

```
designer (React) ─schema.json─▶ SchemaSerializer ─┐
.sql DDL ─▶ Parsing (SqlSchemaParser, dialect auto-detect) ─┼─▶ DatabaseSchema AST ─▶ SQL generators (Pg, SQL Server, MySQL, SQLite, Oracle)
live DB ─▶ Bengine.Introspection (IDatabaseIntrospector) ─┘                       ─▶ code generators (C#, Go, Rust, TS, Python, PHP)
                                                                                   ─▶ SchemaDiffer → migrations / ALTER scripts
```

### `src/Bengine` — core library (no package dependencies; keep it that way)
- **Metadata is the single source of truth.** `Metadata/DbDataTypeRegistry` describes every `DbDataType` (providers, languages, limits, capabilities); `Mapping/` (`ProviderTypeMap`, `LanguageTypeMap`, `TypeMapper`) maps types both ways via `FrozenDictionary`. Generators and validators must read from these — never hardcode a database type name.
- **SQL generation:** `Generators/Sql/SqlGeneratorBase` holds all structural DDL logic; each `*Dialect` (subclass of `SqlDialect`) supplies only tokens (quoting, `SqlDialectFeature` flags, identity syntax, referential actions). Adding provider behavior usually means a dialect token or feature flag, not a branch in the base. `OracleDialect(foldNames)` writes plain names bare for generated DDL but keeps exact names for live objects.
- `Parsing/` is the reverse of the generators (tokenizer → `SqlSchemaParser` → AST, with `SqlDialectDetector`). Changes to generator output often need matching parser changes and vice versa.
- `Diff/SchemaDiffer` + `Generators/Migrations` produce migration and ALTER scripts between two ASTs.
- Ownership rule: a `Column` knows nothing of indexes/keys; `Table` owns its PK, FKs, indexes, checks; `DatabaseSchema` owns tables, views, sequences, triggers.

### Flows → generated API (`src/Bengine`)
- `Models/Flows`: a `Flow` is a table, a trigger (`HttpVerb` + route with `{param}` segments), and ordered `FlowStep`s — `Validate`, then exactly one data step (`List`/`Find`/`Insert`/`Update`/`Delete`), then `Return`. Columns and route/query/body values are referenced by name (`FlowMatch`, `FlowValue`). `Flows/CrudFlows` is the CRUD template (the designer's "CRUD yaratish" calls it through the API); `Validation/FlowValidator` runs inside `DatabaseValidator`.
- `Generators/Api`: `ApiPlanner` resolves the flows for one database and placeholder style into a language-neutral `ApiPlan` (entities, fields with `ApiValueKind`, every endpoint's SQL, insert read-back mode, paging). Each `*ApiGenerator : ApiGeneratorBase` only renders the plan into a project (`ApiProject`: files + setup/start commands); `ApiGenerators.All` lists them, `Providers` says which databases each supports (empty = not written yet).
- Every language keeps the same HTTP contract — JSON keyed by column names, the value encodings, 400/404/409 error shapes, list paging/sorting/filters — pinned by `tests/Bengine.Tests/ApiContract.cs`; `CSharpApiGenerator` is the reference. A behaviour change goes into the contract test and every generator.
- `Running/ProjectRunner` writes a project (skipping unchanged files), runs its setup, starts it, and waits for `GET /health`; `Bengine.Api/Runs.cs` keeps the designer's runs (folders under `~/.local/share/bengine/runs`).

### `src/Bengine.Introspection` — live databases
The only project that references DB drivers (Npgsql, SqlClient, MySqlConnector, Microsoft.Data.Sqlite, ODP.NET managed, MongoDB.Driver, SSH.NET).
- `DatabaseSession` is the façade: it opens a connection and wires the provider's components (`Explorer`, `Introspector`, `Data`, `Writer`, `Query`, `ReadCatalogAsync`), all enlisting in the session's optional explicit transaction via a `TransactionSource` delegate.
- Per provider: `Providers/*SchemaProvider` (introspection into the AST), `Tree/*ObjectTree` (the object-explorer hierarchy; `ObjectExplorer` is the static entry point that opens a pooled connection per call), `Data/Relational*` (paged reads, edits, ad-hoc SQL — identifiers validated and quoted, values always parameters). `Data/DialectFactory` reuses the core generators' dialects for quoting.
- **MongoDB is a parallel path**, not a SQL provider: `Mongo/` implements the same interfaces without a `DbConnection` (shared client per server, a `mongosh`-subset shell parser, no session transactions). It is not a target of the SQL generators, and schema/data compare, dumps, and diagrams are relational-only. Most provider switches check `DatabaseProvider.MongoDb` first.
- `Servers/` holds `ServerStore` (`~/.config/bengine/servers.json`, override with `BENGINE_SERVERS_FILE`), the OS-keyring credential store, and pgAdmin/DataGrip importers. `Sql/` is the editor engine (lexer, script splitting incl. Oracle `/` blocks, completion, inspections, formatter) used by Studio.

### `src/Bengine.Studio` — Avalonia 11 desktop app (MVVM via CommunityToolkit.Mvvm)
- `ExplorerViewModel` is the root view model (split across `ExplorerViewModel.cs` and `ExplorerWorkspace.cs`); every tab is a `DocumentViewModel` subclass (Query, Data, Properties/SQL, Diagram, Activity, Schema/Data Compare).
- Dialogs go through `IDialogService` (implemented by `MainWindow`, faked as `FakeDialogs` in tests) — keep view models free of direct window calls so they stay testable.
- Settings and state live in `~/.config/bengine/` (`studio.json`, `workspace.json` for restored tabs/tree/window). `AvaloniaUseCompiledBindingsByDefault` is `false`.
- `tests/Bengine.Studio.Tests` drives the real window headlessly (`Avalonia.Headless.XUnit`, `[AvaloniaFact]`, Skia rendering) against temp SQLite databases.

### `src/Bengine.Api`, `src/Bengine.Cli`, `designer/`
- The Api is a thin minimal-API wrapper used by the designer: `/api/generate/sql|code|migration/{x}`, `/api/validate/{provider}`, `/api/import/sql`, and for flows `/api/flows/crud/{table}`, `/api/targets`, `/api/generate/api/{language}/{provider}` (zip), `POST|GET|DELETE /api/runs/…` (build, run, poll the log, stop).
- `designer/src/schema/contract.ts` mirrors the C# AST **one-to-one** (enum values are the exact C# member names, properties camelCase) so exported JSON deserializes directly via `SchemaSerializer.FromJson`. Any change to the AST models or enums must be mirrored there (and in `designer/src/schema/enums.ts`). State is a zustand store with undo/redo in `designer/src/state`; flows there hold their table and columns by id (`EditorFlow`) and map to names in `mapping.ts`; `state/run.ts` drives the Run tab. Designer UI labels are in Uzbek.

## Code conventions (from `src/Bengine/SPEC.md`, enforced by existing code)

- File-scoped namespaces with `using` directives placed *after* the `namespace` line.
- XML doc comments on every public member and enum member (`GenerateDocumentationFile` is on).
- `sealed class` for entities, `record` only for immutable value objects; `FrozenDictionary` / read-only collections for maps.
- Enums instead of strings (and instead of `bool` when there are more than two states); no `dynamic`; avoid `object`; no `#region`; `partial` only when required (it is required for CommunityToolkit.Mvvm source generators).
