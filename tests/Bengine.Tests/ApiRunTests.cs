namespace Bengine.Tests;

using System.Collections.Concurrent;
using Bengine.Enums;
using Bengine.Generators.Api;
using Bengine.Running;
using Xunit.Abstractions;

/// <summary>
/// Generates the shop's API in each language, runs it on SQLite, and checks it
/// keeps <see cref="ApiContract"/>; for the server databases, which need a server
/// to run, the generated project is only prepared (restored and built). C# runs
/// always (its tool is the one the tests run with); the other languages run when
/// <c>BENGINE_TEST_API</c> names them (<c>go,python</c>) or is <c>all</c>, and
/// their tool is installed.
/// </summary>
public sealed class ApiRunTests(ITestOutputHelper output)
{
    [Fact]
    public Task The_csharp_api_keeps_the_contract() => RunAsync(Language.CSharp, always: true);

    [Theory]
    [InlineData(Language.Go)]
    [InlineData(Language.Python)]
    [InlineData(Language.Rust)]
    [InlineData(Language.TypeScript)]
    [InlineData(Language.Php)]
    public Task The_api_keeps_the_contract(Language language) => RunAsync(language, always: false);

    [Theory]
    [InlineData(DatabaseProvider.PostgreSql)]
    [InlineData(DatabaseProvider.SqlServer)]
    [InlineData(DatabaseProvider.MySql)]
    [InlineData(DatabaseProvider.Oracle)]
    public async Task The_csharp_api_builds_for_each_database(DatabaseProvider provider)
    {
        // Only SQLite runs without a server; the other databases' code is compiled.
        var project = new CSharpApiGenerator().Generate(FlowSamples.Shop(), provider);
        var directory = Path.Combine(Path.GetTempPath(), "bengine-api-tests", "csharp-" + provider.ToString().ToLowerInvariant());
        await ProjectRunner.WriteAsync(project, directory);
        var lines = new ConcurrentQueue<string>();
        var exit = await ProjectRunner.RunAsync(project.Setup, directory, lines.Enqueue);
        Assert.True(exit == 0, string.Join(Environment.NewLine, lines.TakeLast(60)));
        Assert.DoesNotContain(lines, l => l.Contains("warning CS", StringComparison.Ordinal) || l.Contains("NU190", StringComparison.Ordinal));
    }

    /// <summary>The other languages for each server database: their setup (restore, build, type-check) must succeed.</summary>
    public static TheoryData<Language, DatabaseProvider> ServerTargets()
    {
        var data = new TheoryData<Language, DatabaseProvider>();
        foreach (var language in new[] { Language.Go, Language.Python, Language.Rust, Language.TypeScript, Language.Php })
        {
            foreach (var provider in new[] { DatabaseProvider.PostgreSql, DatabaseProvider.SqlServer, DatabaseProvider.MySql, DatabaseProvider.Oracle })
            {
                data.Add(language, provider);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ServerTargets))]
    public async Task The_api_builds_for_each_database(Language language, DatabaseProvider provider)
    {
        if (Generator(language, always: false) is not { } generator)
        {
            return;
        }

        if (!generator.Providers.Contains(provider))
        {
            output.WriteLine($"The {language} API does not support {provider}; skipping.");
            return;
        }

        var project = generator.Generate(FlowSamples.Shop(), provider);
        var directory = Path.Combine(Path.GetTempPath(), "bengine-api-tests", $"{language}-{provider}".ToLowerInvariant());
        await ProjectRunner.WriteAsync(project, directory);
        var lines = new ConcurrentQueue<string>();
        var exit = await ProjectRunner.RunAsync(project.Setup, directory, lines.Enqueue);
        Assert.True(exit == 0, string.Join(Environment.NewLine, lines.TakeLast(60)));
    }

    // The language's generator when the run asks for it (C# always) and its tool is installed; otherwise null, said why.
    private IApiGenerator? Generator(Language language, bool always)
    {
        var wanted = Environment.GetEnvironmentVariable("BENGINE_TEST_API") ?? string.Empty;
        if (!always && wanted != "all" && !wanted.Split(',').Contains(language.ToString(), StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine($"BENGINE_TEST_API does not name {language}; skipping.");
            return null;
        }

        if (ApiGenerators.For(language) is not { Providers.Count: > 0 } generator)
        {
            output.WriteLine($"{language} has no API generator yet; skipping.");
            return null;
        }

        if (!ProjectRunner.IsAvailable(generator.Tool))
        {
            output.WriteLine($"{generator.Tool} is not installed; skipping.");
            return null;
        }

        return generator;
    }

    private async Task RunAsync(Language language, bool always)
    {
        if (Generator(language, always) is not { } generator)
        {
            return;
        }

        var project = generator.Generate(FlowSamples.Shop(), DatabaseProvider.Sqlite);
        var directory = Path.Combine(Path.GetTempPath(), "bengine-api-tests", language.ToString().ToLowerInvariant() + "-sqlite");
        var database = Path.Combine(directory, "test.db");
        Directory.CreateDirectory(directory);
        File.Delete(database);
        var lines = new ConcurrentQueue<string>();
        try
        {
            await using var api = await ProjectRunner.StartAsync(
                project,
                directory,
                new RunSettings { Environment = new Dictionary<string, string> { ["DB_PATH"] = database } },
                lines.Enqueue);
            await ApiContract.VerifyAsync(api.Url);
        }
        finally
        {
            output.WriteLine(string.Join(Environment.NewLine, lines.TakeLast(120)));
        }
    }
}
