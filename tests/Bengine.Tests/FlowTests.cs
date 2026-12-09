namespace Bengine.Tests;

using Bengine.Enums;
using Bengine.Flows;
using Bengine.Generators.Api;
using Bengine.Models;
using Bengine.Models.Flows;
using Bengine.Models.Options;
using Bengine.Serialization;
using Bengine.Validation;

public class FlowTests
{
    [Fact]
    public void Crud_flows_cover_a_table_with_a_key()
    {
        var flows = CrudFlows.For(FlowSamples.Users);

        Assert.Equal(["users.list", "users.get", "users.create", "users.update", "users.delete"], flows.Select(f => f.Name));
        Assert.Equal("/users/{id}", flows[1].Trigger.Route);
        var create = flows[2];
        Assert.Equal(HttpVerb.Post, create.Trigger.Method);
        Assert.Equal([FlowStepKind.Validate, FlowStepKind.Insert, FlowStepKind.Return], create.Steps.Select(s => s.Kind));
        Assert.Equal(["email", "age", "active", "created_at"], create.Steps[1].Fields);
        Assert.Equal(201, create.Steps[2].Status);
        Assert.DoesNotContain("id", flows[3].Steps[1].Fields);
    }

    [Fact]
    public void A_table_without_a_key_gets_list_and_create()
    {
        var log = new Table { Name = "AuditLog", Columns = [new Column { Name = "message", Type = ColumnTypeOptions.Of(DbDataType.Text) }] };

        var flows = CrudFlows.For(log);

        Assert.Equal(["AuditLog.list", "AuditLog.create"], flows.Select(f => f.Name));
        Assert.Equal("/audit-log", flows[0].Trigger.Route);
    }

    [Fact]
    public void Crud_flows_are_valid()
    {
        var result = new DatabaseValidator().Validate(FlowSamples.Shop(), DatabaseProvider.Sqlite);

        Assert.True(result.IsValid, string.Join("\n", result.Errors.Select(e => $"{e.Path}: {e.Message}")));
    }

    [Fact]
    public void Flows_round_trip_through_json()
    {
        var schema = FlowSamples.Shop();

        var json = SchemaSerializer.ToJson(schema);
        var back = SchemaSerializer.FromJson(json);

        Assert.Contains("\"flows\"", json);
        Assert.Contains("\"method\": \"Post\"", json);
        Assert.Equal(json, SchemaSerializer.ToJson(back));
        Assert.Equal(schema.Flows.Count, back.Flows.Count);
    }

    [Fact]
    public void A_schema_without_flows_still_loads()
    {
        var schema = SchemaSerializer.FromJson("""{ "name": "x", "tables": [] }""");

        Assert.Empty(schema.Flows);
    }

    [Theory]
    [InlineData("users", "/users", "flow.route.duplicate")]
    [InlineData("ghosts", "/ghosts", "flow.table.unknown")]
    [InlineData("users", "users", "flow.route.invalid")]
    [InlineData("users", "/users/{id}/{id}", "flow.route.invalid")]
    [InlineData("users", "/a b", "flow.route.invalid")]
    public void The_validator_names_what_is_wrong_with_a_flow(string table, string route, string code)
    {
        var extra = new Flow
        {
            Name = "extra",
            Table = table,
            Trigger = new FlowTrigger { Method = HttpVerb.Get, Route = route },
            Steps = [new FlowStep { Kind = FlowStepKind.List }, new FlowStep { Kind = FlowStepKind.Return, Status = 200 }],
        };
        var schema = FlowSamples.Shop();
        schema = new DatabaseSchema { Name = schema.Name, Tables = schema.Tables, Flows = [.. schema.Flows, extra] };

        var result = new FlowValidator().Validate(schema, DatabaseProvider.Sqlite);

        Assert.Contains(result.Errors, e => e.Code == code);
    }

    [Fact]
    public void The_validator_checks_the_steps()
    {
        var flow = new Flow
        {
            Name = "users.broken",
            Table = "users",
            Trigger = new FlowTrigger { Method = HttpVerb.Put, Route = "/users/{key}" },
            Steps =
            [
                new FlowStep { Kind = FlowStepKind.Update, Fields = ["id", "nickname", "email"], Match = [new FlowMatch { Column = "email", Value = FlowValue.Route("id") }] },
                new FlowStep { Kind = FlowStepKind.Find, Match = [new FlowMatch { Column = "id", Value = FlowValue.Route("key") }] },
            ],
        };
        var schema = new DatabaseSchema { Name = "x", Tables = [FlowSamples.Users], Flows = [flow] };

        var codes = new FlowValidator().Validate(schema, DatabaseProvider.Sqlite).Errors.Select(e => e.Code).ToList();

        Assert.Contains("flow.steps.return", codes);
        Assert.Contains("flow.steps.data", codes);
        Assert.Contains("flow.step.column.readOnly", codes);
        Assert.Contains("flow.step.column.unknown", codes);
        Assert.Contains("flow.step.match.route", codes);
        Assert.Contains("flow.step.update.matched", codes);
    }

    [Fact]
    public void Oracle_cannot_filter_or_sort_on_a_lob()
    {
        var list = new Flow
        {
            Name = "orders.search",
            Table = "orders",
            Trigger = new FlowTrigger { Method = HttpVerb.Get, Route = "/orders/search" },
            Steps = [new FlowStep { Kind = FlowStepKind.List, Filters = ["note"], Sorts = ["note"] }, new FlowStep { Kind = FlowStepKind.Return, Status = 200 }],
        };
        var schema = new DatabaseSchema { Name = "x", Tables = [FlowSamples.Users, FlowSamples.Orders], Flows = [list] };

        Assert.Single(new FlowValidator().Validate(schema, DatabaseProvider.Oracle).Errors, e => e.Code == "flow.step.column.notSearchable");
        Assert.True(new FlowValidator().Validate(schema, DatabaseProvider.PostgreSql).IsValid);
        Assert.DoesNotContain("note", CrudFlows.For(FlowSamples.Orders)[0].Steps[0].Filters);
    }

    [Fact]
    public void The_plan_creates_referenced_tables_first()
    {
        var plan = ApiPlanner.Plan(FlowSamples.Shop(), DatabaseProvider.Sqlite, PlaceholderStyle.Question);

        var creates = plan.SchemaStatements.Where(s => s.StartsWith("CREATE TABLE", StringComparison.Ordinal)).ToList();
        Assert.Contains("users", creates[0]);
        Assert.Contains("orders", creates[1]);
        Assert.All(plan.SchemaStatements, s => Assert.False(s.EndsWith(';')));
    }

    [Theory]
    [InlineData(DatabaseProvider.PostgreSql, ApiInsertMode.Returning, ApiPaging.LimitOffset)]
    [InlineData(DatabaseProvider.Sqlite, ApiInsertMode.Returning, ApiPaging.LimitOffset)]
    [InlineData(DatabaseProvider.SqlServer, ApiInsertMode.Returning, ApiPaging.OffsetFetch)]
    [InlineData(DatabaseProvider.MySql, ApiInsertMode.LastInsertId, ApiPaging.LimitOffset)]
    [InlineData(DatabaseProvider.Oracle, ApiInsertMode.ReturningInto, ApiPaging.OffsetFetch)]
    public void The_plan_reads_an_insert_back_the_way_the_database_can(DatabaseProvider provider, ApiInsertMode mode, ApiPaging paging)
    {
        var plan = ApiPlanner.Plan(FlowSamples.Shop(), provider, PlaceholderStyle.AtNamed);

        var create = plan.Endpoints.Single(e => e.Flow.Name == "users.create");
        Assert.Equal(mode, create.Insert!.Mode);
        Assert.Equal(paging, plan.Paging);
        Assert.Equal(201, create.Status);
    }

    [Fact]
    public void The_plan_writes_statements_in_the_driver_s_placeholders()
    {
        var plan = ApiPlanner.Plan(FlowSamples.Shop(), DatabaseProvider.PostgreSql, PlaceholderStyle.Dollar);

        var get = plan.Endpoints.Single(e => e.Flow.Name == "users.get");
        Assert.Equal("""SELECT "id", "email", "age", "active", "created_at" FROM "users" WHERE "id" = $1""", get.Find!.Sql);
        Assert.Equal(FlowValue.Route("id"), get.Find.Parameters.Single().Value);
        Assert.Equal(ApiValueKind.Integer, get.RouteParameters.Single().Field.Kind);
    }

    [Fact]
    public void The_csharp_generator_writes_a_project()
    {
        var project = new CSharpApiGenerator().Generate(FlowSamples.Shop(), DatabaseProvider.Sqlite);

        Assert.Equal("shop-api", project.Name);
        Assert.Contains(project.Files, f => f.Path == "ShopApi.csproj" && f.Content.Contains("Microsoft.Data.Sqlite"));
        Assert.Contains(project.Files, f => f.Path == "README.md" && f.Content.Contains("| POST | `/users` | users.create | 201 |"));
        Assert.Contains(project.Files, f => f.Path == "Endpoints.cs" && f.Content.Contains("app.MapPut(\"/users/{id}\""));
    }

    [Fact]
    public void A_generator_refuses_a_schema_without_flows()
    {
        var schema = new DatabaseSchema { Name = "x", Tables = [FlowSamples.Users] };

        var error = Assert.Throws<InvalidOperationException>(() => new CSharpApiGenerator().Generate(schema, DatabaseProvider.Sqlite));

        Assert.Contains("no flows", error.Message);
    }
}
