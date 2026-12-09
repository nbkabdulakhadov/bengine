using System.Collections.Concurrent;
using Bengine.Enums;
using Bengine.Generators.Api;
using Bengine.Running;

/// <summary>Where a run of a generated API is.</summary>
enum RunState
{
    /// <summary>Writing, restoring, and building the project, then waiting for it to answer.</summary>
    Preparing,

    /// <summary>The API answers at its URL.</summary>
    Running,

    /// <summary>Preparing failed, or the API stopped on its own.</summary>
    Failed,

    /// <summary>Stopped on request.</summary>
    Stopped,
}

/// <summary>The database a run talks to, when it is not SQLite (which runs in the run's folder).</summary>
record RunDatabase(string? Host, int? Port, string? Name, string? User, string? Password);

/// <summary>
/// The generated APIs the designer runs, each in a folder under the user's local
/// application data (<c>~/.local/share/bengine/runs</c>). A run keeps its folder between runs of the
/// same schema, language, and database, so builds are incremental; starting one stops
/// the run before it in that folder. A SQLite database lives in the folder and starts
/// over when the schema's DDL changes.
/// </summary>
sealed class RunManager
{
    private readonly ConcurrentDictionary<string, ApiRun> _runs = new();
    // On disk, not in the temp folder (a RAM disk on many Linux systems), since builds keep their dependencies there.
    private readonly string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "bengine",
        "runs");

    /// <summary>Starts a run of a generated project.</summary>
    public async Task<ApiRun> StartAsync(ApiProject project, RunDatabase? database)
    {
        var key = $"{project.Name}-{project.Language}-{project.Provider}".ToLowerInvariant();
        foreach (var previous in _runs.Values.Where(r => r.Key == key))
        {
            await previous.StopAsync();
            _runs.TryRemove(previous.Id, out _);
        }

        var directory = Path.Combine(_root, key);
        var environment = new Dictionary<string, string>();
        if (project.Provider == DatabaseProvider.Sqlite)
        {
            var file = Path.Combine(directory, "app.db");
            var ddl = project.Files.FirstOrDefault(f => f.Path == "schema.sql")?.Content;
            var previousDdl = Path.Combine(directory, "schema.sql");
            if (File.Exists(previousDdl) && File.ReadAllText(previousDdl) != ddl)
            {
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                {
                    File.Delete(file + suffix);
                }
            }

            environment["DB_PATH"] = file;
        }
        else if (database is not null)
        {
            Put(environment, "DB_HOST", database.Host);
            Put(environment, "DB_PORT", database.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Put(environment, "DB_NAME", database.Name);
            Put(environment, "DB_USER", database.User);
            Put(environment, "DB_PASSWORD", database.Password);
        }

        var run = new ApiRun(key, project, directory, new RunSettings { Environment = environment, StartTimeout = TimeSpan.FromMinutes(3) });
        _runs[run.Id] = run;
        run.Begin();
        return run;
    }

    /// <summary>Finds a run.</summary>
    public ApiRun? Find(string id) => _runs.GetValueOrDefault(id);

    /// <summary>Stops every run (when the API shuts down).</summary>
    public void StopAll() => Task.WaitAll([.. _runs.Values.Select(r => r.StopAsync())], TimeSpan.FromSeconds(10));

    private static void Put(Dictionary<string, string> environment, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            environment[name] = value;
        }
    }
}

/// <summary>One run of a generated API: its state, its URL, and what its commands printed.</summary>
sealed class ApiRun(string key, ApiProject project, string directory, RunSettings settings)
{
    private const int MaxLines = 5000;
    private readonly List<string> _log = [];
    private readonly CancellationTokenSource _stop = new();
    private RunningProject? _running;
    private int _dropped;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];

    public string Key => key;

    public RunState State { get; private set; } = RunState.Preparing;

    public Uri? Url { get; private set; }

    public string? Error { get; private set; }

    public void Begin() => _ = Task.Run(async () =>
    {
        try
        {
            _running = await ProjectRunner.StartAsync(project, directory, settings, Log, _stop.Token);
            Url = _running.Url;
            State = RunState.Running;
            Log($"The API answers at {Url}");
            while (!_stop.IsCancellationRequested && !_running.HasExited)
            {
                await Task.Delay(1000, _stop.Token);
            }

            if (!_stop.IsCancellationRequested)
            {
                Fail("The API stopped on its own.");
            }
        }
        catch (OperationCanceledException)
        {
            State = RunState.Stopped;
        }
        catch (Exception ex) when (ex is ProjectRunException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Fail(ex.Message);
        }
    });

    public async Task StopAsync()
    {
        if (State is RunState.Failed or RunState.Stopped && _running is null)
        {
            return;
        }

        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running.DisposeAsync();
            _running = null;
        }

        if (State != RunState.Failed)
        {
            State = RunState.Stopped;
            Log("Stopped.");
        }
    }

    /// <summary>The run as the designer polls it: the log from line <paramref name="from"/> on.</summary>
    public object Snapshot(int from)
    {
        lock (_log)
        {
            var start = Math.Clamp(from - _dropped, 0, _log.Count);
            return new
            {
                id = Id,
                language = project.Language.ToString(),
                provider = project.Provider.ToString(),
                framework = project.Framework.ToString(),
                state = State.ToString(),
                url = Url?.ToString(),
                error = Error,
                log = _log.Skip(start).ToList(),
                next = _dropped + _log.Count,
            };
        }
    }

    private void Fail(string message)
    {
        Error = message;
        State = RunState.Failed;
        Log(message);
    }

    private void Log(string line)
    {
        lock (_log)
        {
            _log.Add(line);
            if (_log.Count > MaxLines)
            {
                _log.RemoveAt(0);
                _dropped++;
            }
        }
    }
}
