namespace Bengine.Running;

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Bengine.Generators.Api;

/// <summary>
/// How a generated API is started: where it listens and the environment it gets
/// (the <c>DB_*</c> variables that say which database it talks to).
/// </summary>
public sealed class RunSettings
{
    /// <summary>Gets the address the API listens on.</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>Gets the port, or <c>null</c> for a free one.</summary>
    public int? Port { get; init; }

    /// <summary>Gets the environment variables the API gets, besides <c>HOST</c> and <c>PORT</c>.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets how long the API may take to answer <c>/health</c> once started.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// The failure of a generated project's command, with what it printed.
/// </summary>
public sealed class ProjectRunException : Exception
{
    /// <summary>Initializes the exception.</summary>
    /// <param name="message">What failed.</param>
    public ProjectRunException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A generated API that is running. Disposing it stops it, with every process it started.
/// </summary>
public sealed class RunningProject : IAsyncDisposable
{
    private readonly Process _process;

    internal RunningProject(Process process, Uri url)
    {
        _process = process;
        Url = url;
    }

    /// <summary>Gets where the API answers.</summary>
    public Uri Url { get; }

    /// <summary>Gets a value indicating whether the API has stopped on its own.</summary>
    public bool HasExited => _process.HasExited;

    /// <summary>Stops the API.</summary>
    /// <returns>A task that completes when it has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // It had already stopped.
        }

        _process.Dispose();
    }
}

/// <summary>
/// Writes a generated project to a folder, prepares it with its setup commands,
/// and starts it, waiting until it answers <c>/health</c>.
/// </summary>
public static class ProjectRunner
{
    /// <summary>Gets a value indicating whether a program can be found on the <c>PATH</c>.</summary>
    /// <param name="program">The program's name.</param>
    /// <returns><c>true</c> when it is there.</returns>
    public static bool IsAvailable(string program) => Find(program) is not null;

    /// <summary>
    /// Writes a project's files to a folder. A file whose content has not changed is
    /// left alone, so the project's tools rebuild only what changed.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="directory">The folder.</param>
    /// <param name="cancellationToken">Cancels the writing.</param>
    /// <returns>A task that completes when the files are written.</returns>
    public static async Task WriteAsync(ApiProject project, string directory, CancellationToken cancellationToken = default)
    {
        foreach (var file in project.Files)
        {
            var path = Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) == file.Content)
            {
                continue;
            }

            await File.WriteAllTextAsync(path, file.Content, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Packs a project's files into a zip, in a folder named after the project.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The zip.</returns>
    public static byte[] Zip(ApiProject project)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in project.Files)
            {
                var entry = archive.CreateEntry($"{project.Name}/{file.Path}", CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(file.Content);
            }
        }

        return stream.ToArray();
    }

    /// <summary>Runs commands in a project's folder, in order, until one fails.</summary>
    /// <param name="commands">The commands (a project's setup).</param>
    /// <param name="directory">The project's folder.</param>
    /// <param name="log">Receives each line the commands print.</param>
    /// <param name="cancellationToken">Cancels the commands.</param>
    /// <returns>0 when every command succeeded; otherwise the failed one's exit code.</returns>
    /// <exception cref="ProjectRunException">A command's program is not installed.</exception>
    public static async Task<int> RunAsync(
        IReadOnlyList<ProjectCommand> commands,
        string directory,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        var settings = new RunSettings();
        foreach (var command in commands)
        {
            log("$ " + command);
            using var process = Launch(command, directory, settings.Environment, settings, 8080, log);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                return process.ExitCode;
            }
        }

        return 0;
    }

    /// <summary>Writes, prepares, and starts a project.</summary>
    /// <param name="project">The project.</param>
    /// <param name="directory">The folder to run it in; kept between runs, so builds are incremental.</param>
    /// <param name="settings">Where it listens and its environment.</param>
    /// <param name="log">Receives each line the commands print.</param>
    /// <param name="cancellationToken">Cancels the preparation or the start.</param>
    /// <returns>The running API.</returns>
    /// <exception cref="ProjectRunException">A tool is missing, a command failed, or the API did not start.</exception>
    public static async Task<RunningProject> StartAsync(
        ApiProject project,
        string directory,
        RunSettings settings,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        await WriteAsync(project, directory, cancellationToken).ConfigureAwait(false);
        var port = settings.Port ?? FreePort();
        var environment = new Dictionary<string, string>(settings.Environment)
        {
            ["HOST"] = settings.Host,
            ["PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        foreach (var command in project.Setup)
        {
            log("$ " + command);
            using var process = Launch(command, directory, environment, settings, port, log);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new ProjectRunException($"'{command}' failed with exit code {process.ExitCode}.");
            }
        }

        log("$ " + project.Start);
        var started = Launch(project.Start, directory, environment, settings, port, log);
        var url = new Uri($"http://{(settings.Host is "0.0.0.0" or "::" ? "127.0.0.1" : settings.Host)}:{port}/");
        var running = new RunningProject(started, url);
        try
        {
            await WaitForHealthAsync(started, url, settings.StartTimeout, cancellationToken).ConfigureAwait(false);
            return running;
        }
        catch
        {
            await running.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task WaitForHealthAsync(Process process, Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new ProjectRunException($"The API stopped with exit code {process.ExitCode} before it answered.");
            }

            try
            {
                using var response = await client.GetAsync(new Uri(url, "health"), cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        throw new ProjectRunException($"The API did not answer {url}health within {timeout.TotalSeconds:0} seconds.");
    }

    private static Process Launch(
        ProjectCommand command,
        string directory,
        IReadOnlyDictionary<string, string> environment,
        RunSettings settings,
        int port,
        Action<string> log)
    {
        string Expand(string text) => text
            .Replace("{port}", port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{host}", settings.Host, StringComparison.Ordinal);

        var program = Expand(command.Program);
        var arguments = command.Arguments.Select(Expand).ToList();
        program = program.Contains('/') || program.Contains('\\')
            ? Path.GetFullPath(Path.Combine(directory, program))
            : Find(program) ?? throw new ProjectRunException($"'{program}' is not installed (it is not on the PATH).");

        if (OperatingSystem.IsWindows() && (program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            arguments.InsertRange(0, ["/d", "/c", program]);
            program = "cmd.exe";
        }

        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            info.Environment[name] = value;
        }

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                log(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                log(e.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            process.Dispose();
            throw new ProjectRunException($"'{command}' could not start: {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static string? Find(string program)
    {
        var path = System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows()
            ? (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';').Prepend(string.Empty)
            : [string.Empty];

        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder, program + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
