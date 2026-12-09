namespace Bengine.Flows;

using Bengine.Models;
using Bengine.Models.Flows;

/// <summary>
/// Finds the table and the columns a flow names. Names compare without regard to
/// case; a flow without a table schema names the table of that name when only one
/// table has it.
/// </summary>
public static class FlowTables
{
    /// <summary>Finds the table a flow works on.</summary>
    /// <param name="schema">The schema.</param>
    /// <param name="flow">The flow.</param>
    /// <returns>The table, or <c>null</c> when there is none (or the name is ambiguous).</returns>
    public static Table? Find(DatabaseSchema schema, Flow flow)
    {
        var named = schema.Tables.Where(t => string.Equals(t.Name, flow.Table, StringComparison.OrdinalIgnoreCase)).ToList();
        if (flow.TableSchema is { } wanted)
        {
            return named.FirstOrDefault(t => string.Equals(t.Schema, wanted, StringComparison.OrdinalIgnoreCase));
        }

        return named.Count == 1 ? named[0] : named.FirstOrDefault(t => t.Schema is null);
    }

    /// <summary>Finds a column of a table by name.</summary>
    /// <param name="table">The table.</param>
    /// <param name="name">The column's name.</param>
    /// <returns>The column, or <c>null</c>.</returns>
    public static Column? Column(Table table, string name) =>
        table.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}
