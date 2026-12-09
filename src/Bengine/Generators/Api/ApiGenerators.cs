namespace Bengine.Generators.Api;

using Bengine.Enums;
using Bengine.Models;
using Bengine.Validation;

/// <summary>
/// The API generators, one per language, and the checks a schema passes before one runs.
/// </summary>
public static class ApiGenerators
{
    /// <summary>Gets every generator, in the order of <see cref="Language"/>.</summary>
    public static IReadOnlyList<IApiGenerator> All { get; } =
    [
        new CSharpApiGenerator(),
        new GoApiGenerator(),
        new RustApiGenerator(),
        new TypeScriptApiGenerator(),
        new PythonApiGenerator(),
        new PhpApiGenerator(),
    ];

    /// <summary>Gets the generator of a language.</summary>
    /// <param name="language">The language.</param>
    /// <returns>The generator, or <c>null</c> when the language has none yet.</returns>
    public static IApiGenerator? For(Language language) => All.FirstOrDefault(g => g.Language == language);

    /// <summary>Checks that a schema can be generated to an API in a language, for a database.</summary>
    /// <param name="schema">The schema.</param>
    /// <param name="generator">The language's generator.</param>
    /// <param name="provider">The database.</param>
    /// <returns>The schema's validation for the database, with what the generator itself needs.</returns>
    public static ValidationResult Validate(DatabaseSchema schema, IApiGenerator generator, DatabaseProvider provider)
    {
        var messages = new List<ValidationMessage>();
        if (!generator.Providers.Contains(provider))
        {
            messages.Add(ValidationMessage.Error(
                "api.provider.unsupported",
                generator.Providers.Count == 0
                    ? $"The {generator.Language} API generator is not written yet."
                    : $"The {generator.Language} API does not support {provider}; it supports {string.Join(", ", generator.Providers)}."));
            return ValidationResult.From(messages);
        }

        if (schema.Flows.Count == 0)
        {
            messages.Add(ValidationMessage.Error("api.flows.empty", "The schema has no flows: an API needs at least one."));
        }

        messages.AddRange(new DatabaseValidator().Validate(schema, provider).Messages);
        return ValidationResult.From(messages);
    }
}
