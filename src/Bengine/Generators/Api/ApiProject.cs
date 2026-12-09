namespace Bengine.Generators.Api;

using Bengine.Enums;

/// <summary>
/// A generated API: its files and the commands that prepare and start it.
/// </summary>
public sealed class ApiProject
{
    /// <summary>Gets the project's name, fit for a folder (<c>shop-api</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Gets the language the project is written in.</summary>
    public required Language Language { get; init; }

    /// <summary>Gets the web framework the project uses.</summary>
    public required ApiFramework Framework { get; init; }

    /// <summary>Gets the database the project talks to.</summary>
    public required DatabaseProvider Provider { get; init; }

    /// <summary>Gets the files, with paths relative to the project's folder and <c>/</c> between folders.</summary>
    public required IReadOnlyList<ProjectFile> Files { get; init; }

    /// <summary>Gets the commands that prepare the project (restore, build), run in order in its folder.</summary>
    public required IReadOnlyList<ProjectCommand> Setup { get; init; }

    /// <summary>Gets the command that starts the API, run in its folder.</summary>
    public required ProjectCommand Start { get; init; }
}

/// <summary>
/// A file of a generated project.
/// </summary>
public sealed record ProjectFile
{
    /// <summary>Gets the path relative to the project's folder, with <c>/</c> between folders.</summary>
    public required string Path { get; init; }

    /// <summary>Gets the content.</summary>
    public required string Content { get; init; }
}

/// <summary>
/// A command run in a generated project's folder. In <see cref="Program"/> and
/// <see cref="Arguments"/>, <c>{port}</c> and <c>{host}</c> stand for where the API listens.
/// </summary>
public sealed record ProjectCommand
{
    /// <summary>Gets the program: a name looked up on the <c>PATH</c>, or a path relative to the project's folder.</summary>
    public required string Program { get; init; }

    /// <summary>Gets the arguments.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Gets the command as one line, for a README.</summary>
    public override string ToString() =>
        string.Join(' ', new[] { Program }.Concat(Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
}
