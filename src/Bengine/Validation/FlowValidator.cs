namespace Bengine.Validation;

using Bengine.Enums;
using Bengine.Flows;
using Bengine.Models;
using Bengine.Models.Flows;

/// <summary>
/// Validates a schema's flows: unique names and routes, a table that exists, and
/// steps that fit together — the columns they name exist, the values they take
/// from the route are its parameters, and each flow does one thing with its table
/// and then returns.
/// </summary>
public sealed class FlowValidator : IValidator<DatabaseSchema>
{
    /// <summary>The largest page a list can return.</summary>
    public const int MaxPageSize = 1000;

    private static readonly FlowStepKind[] DataKinds =
        [FlowStepKind.List, FlowStepKind.Find, FlowStepKind.Insert, FlowStepKind.Update, FlowStepKind.Delete];

    /// <inheritdoc />
    public ValidationResult Validate(DatabaseSchema target, DatabaseProvider provider)
    {
        var messages = new List<ValidationMessage>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routes = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < target.Flows.Count; i++)
        {
            var flow = target.Flows[i];
            var path = string.IsNullOrWhiteSpace(flow.Name) ? $"flows[{i}]" : flow.Name;
            if (string.IsNullOrWhiteSpace(flow.Name))
            {
                messages.Add(ValidationMessage.Error("flow.name.empty", "A flow needs a name.", path));
            }
            else if (!names.Add(flow.Name))
            {
                messages.Add(ValidationMessage.Error("flow.name.duplicate", $"Two flows are named '{flow.Name}'.", path));
            }

            if (FlowRoute.Problem(flow.Trigger.Route) is { } problem)
            {
                messages.Add(ValidationMessage.Error("flow.route.invalid", $"The route '{flow.Trigger.Route}' is not valid: {problem}.", path));
            }
            else
            {
                var endpoint = $"{flow.Trigger.Method} {FlowRoute.Shape(flow.Trigger.Route)}";
                if (routes.TryGetValue(endpoint, out var other))
                {
                    messages.Add(ValidationMessage.Error(
                        "flow.route.duplicate",
                        $"'{flow.Trigger.Method.ToString().ToUpperInvariant()} {flow.Trigger.Route}' is also the route of '{other}'.",
                        path));
                }
                else
                {
                    routes[endpoint] = path;
                }
            }

            if (FlowTables.Find(target, flow) is not { } table)
            {
                messages.Add(ValidationMessage.Error("flow.table.unknown", $"The flow works on '{flow.Table}', which is not a table of the schema.", path));
                continue;
            }

            ValidateSteps(flow, table, provider, path, messages);
        }

        return ValidationResult.From(messages);
    }

    private static void ValidateSteps(Flow flow, Table table, DatabaseProvider provider, string path, List<ValidationMessage> messages)
    {
        var steps = flow.Steps;
        if (steps.Count == 0 || steps[^1].Kind != FlowStepKind.Return)
        {
            messages.Add(ValidationMessage.Error("flow.steps.return", "A flow ends with a Return step.", path));
        }

        var data = steps.Where(s => DataKinds.Contains(s.Kind)).ToList();
        if (data.Count != 1)
        {
            messages.Add(ValidationMessage.Error(
                "flow.steps.data",
                $"A flow does one thing with its table — List, Find, Insert, Update, or Delete — and this one does {data.Count}.",
                path));
        }

        var routeParameters = FlowRoute.Parameters(flow.Trigger.Route);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var at = $"{path}.steps[{i}]";
            switch (step.Kind)
            {
                case FlowStepKind.Validate:
                    Columns(table, step.Fields, at, "fields", messages);
                    if (!steps.Skip(i + 1).Any(s => s.Kind is FlowStepKind.Insert or FlowStepKind.Update))
                    {
                        messages.Add(ValidationMessage.Error("flow.step.validate.target", "A Validate step comes before the Insert or Update whose body it checks.", at));
                    }

                    break;

                case FlowStepKind.List:
                    Columns(table, step.Filters, at, "filters", messages);
                    Columns(table, step.Sorts, at, "sorts", messages);
                    Searchable(table, [.. step.Filters, .. step.Sorts], provider, at, messages);
                    if (step.PageSize is < 1 or > MaxPageSize)
                    {
                        messages.Add(ValidationMessage.Error("flow.step.pageSize", $"A page holds 1 to {MaxPageSize} rows.", at));
                    }

                    break;

                case FlowStepKind.Find:
                case FlowStepKind.Delete:
                    Matches(table, step, routeParameters, at, messages);
                    break;

                case FlowStepKind.Insert:
                    Writable(table, step.Fields, at, messages);
                    break;

                case FlowStepKind.Update:
                    Matches(table, step, routeParameters, at, messages);
                    Writable(table, step.Fields, at, messages);
                    if (step.Fields.Count == 0)
                    {
                        messages.Add(ValidationMessage.Error("flow.step.fields.empty", "An Update sets at least one field.", at));
                    }

                    foreach (var field in step.Fields.Where(f => step.Match.Any(m => string.Equals(m.Column, f, StringComparison.OrdinalIgnoreCase))))
                    {
                        messages.Add(ValidationMessage.Error("flow.step.update.matched", $"'{field}' finds the row, so the Update does not also set it.", at));
                    }

                    break;

                case FlowStepKind.Return:
                    if (step.Status is not (>= 100 and <= 599))
                    {
                        messages.Add(ValidationMessage.Error("flow.step.status", "A Return answers with an HTTP status from 100 to 599.", at));
                    }

                    if (i != steps.Count - 1)
                    {
                        messages.Add(ValidationMessage.Error("flow.steps.return", "Return is the last step.", at));
                    }

                    break;
            }
        }
    }

    private static void Columns(Table table, IReadOnlyList<string> names, string at, string member, List<ValidationMessage> messages)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (FlowTables.Column(table, name) is null)
            {
                messages.Add(ValidationMessage.Error("flow.step.column.unknown", $"'{name}' ({member}) is not a column of '{table.Name}'.", at));
            }
            else if (!seen.Add(name))
            {
                messages.Add(ValidationMessage.Error("flow.step.column.duplicate", $"'{name}' appears twice in {member}.", at));
            }
        }
    }

    // Oracle keeps unbounded text, binary, JSON, and XML in LOBs, which it can neither compare with = nor sort.
    private static void Searchable(Table table, IReadOnlyList<string> names, DatabaseProvider provider, string at, List<ValidationMessage> messages)
    {
        if (provider != DatabaseProvider.Oracle)
        {
            return;
        }

        foreach (var column in names.Select(n => FlowTables.Column(table, n)).OfType<Column>().Where(c => !CrudFlows.IsSearchable(c)).DistinctBy(c => c.Name))
        {
            messages.Add(ValidationMessage.Error(
                "flow.step.column.notSearchable",
                $"Oracle cannot filter or sort on '{column.Name}' ({column.Type.DataType} is a LOB there).",
                at));
        }
    }

    private static void Writable(Table table, IReadOnlyList<string> names, string at, List<ValidationMessage> messages)
    {
        Columns(table, names, at, "fields", messages);
        foreach (var column in names.Select(n => FlowTables.Column(table, n)).OfType<Column>().Where(c => !CrudFlows.IsWritable(c)))
        {
            messages.Add(ValidationMessage.Error(
                "flow.step.column.readOnly",
                $"'{column.Name}' is {(column.IsGenerated ? "computed" : "an identity")}: the database gives its value.",
                at));
        }
    }

    private static void Matches(Table table, FlowStep step, IReadOnlyList<string> routeParameters, string at, List<ValidationMessage> messages)
    {
        if (step.Match.Count == 0)
        {
            messages.Add(ValidationMessage.Error("flow.step.match.empty", $"A {step.Kind} says which row it works on (match).", at));
        }

        Columns(table, [.. step.Match.Select(m => m.Column)], at, "match", messages);
        foreach (var match in step.Match.Where(m => m.Value.Source == FlowValueSource.Route))
        {
            if (!routeParameters.Contains(match.Value.Name, StringComparer.OrdinalIgnoreCase))
            {
                messages.Add(ValidationMessage.Error("flow.step.match.route", $"'{match.Value.Name}' is not a parameter of the route.", at));
            }
        }
    }
}
