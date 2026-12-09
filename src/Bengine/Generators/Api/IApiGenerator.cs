namespace Bengine.Generators.Api;

using Bengine.Enums;
using Bengine.Models;

/// <summary>
/// Generates a runnable API, in one language and web framework, from a schema's flows.
/// </summary>
public interface IApiGenerator
{
    /// <summary>Gets the language.</summary>
    Language Language { get; }

    /// <summary>Gets the web framework.</summary>
    ApiFramework Framework { get; }

    /// <summary>Gets the program a machine needs to prepare and start the project (<c>dotnet</c>, <c>go</c>, …).</summary>
    string Tool { get; }

    /// <summary>Gets the databases the generated API can talk to.</summary>
    IReadOnlyList<DatabaseProvider> Providers { get; }

    /// <summary>Generates the project.</summary>
    /// <param name="schema">The schema, with valid flows.</param>
    /// <param name="provider">The database the API talks to.</param>
    /// <returns>The project.</returns>
    /// <exception cref="InvalidOperationException">The schema is not valid, has no flows, or the database is not one of <see cref="Providers"/>.</exception>
    ApiProject Generate(DatabaseSchema schema, DatabaseProvider provider);
}
