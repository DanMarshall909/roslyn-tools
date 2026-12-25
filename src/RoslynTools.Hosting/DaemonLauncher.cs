using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using RoslynTools.Configuration;

namespace RoslynTools.Daemon.Rpc;

internal sealed record DaemonLaunchOptions(TimeSpan IdleTimeout)
{
    /// <summary>How long to wait for another rt process that holds the engine.</summary>
    internal TimeSpan EngineWaitLimit { get; init; } = EngineUnavailableException.DefaultWaitLimit;

    internal const string IdleTimeoutEnvironmentVariable = "RT_DAEMON_IDLE_TIMEOUT_SECONDS";
    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(10);

    internal static DaemonLaunchOptions FromEnvironment(
        Func<string, string?> getEnvironmentVariable)
    {
        var configured = getEnvironmentVariable(IdleTimeoutEnvironmentVariable);
        return double.TryParse(
                   configured,
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out var seconds)
               && seconds > 0
            ? new DaemonLaunchOptions(TimeSpan.FromSeconds(seconds))
            : new DaemonLaunchOptions(DefaultIdleTimeout);
    }

    internal static DaemonLaunchOptions FromConfiguration(EffectiveDaemonConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new DaemonLaunchOptions(configuration.IdleTimeout);
    }
}

/// <summary>How to start the daemon.</summary>
/// <param name="Directory">The folder that holds the rt build this command runs.</param>
internal sealed record DaemonLaunchCommand(string FileName, IReadOnlyList<string> Arguments, string Directory);

/// <summary>
///     Starts the sibling rt daemon without allowing its output into a host protocol. A lock file
///     makes one client start it while the others wait for the same daemon.
/// </summary>
internal sealed class DaemonLauncher : IDaemonLauncher
{
    internal const string SdkDirectoryOption = "--sdk-directory";
    private const int MaximumSpawnAttempts = 5;
    private const string SelfContainedMarker = "\"includedFrameworks\"";
    private static readonly UTF8Encoding NoBom = new(false, true);
    private static readonly TimeSpan AcknowledgementTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private readonly DaemonLaunchOptions _options;

    internal DaemonLauncher()
        : this(DaemonLaunchOptions.FromEnvironment(Environment.GetEnvironmentVariable))
    {
    }

    internal DaemonLauncher(DaemonLaunchOptions options)
    {
        _options = options;
    }

    public async Task<bool> EnsureStartedAsync(
        string? sdkDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var waited = Stopwatch.StartNew();
        while (!await IsPipeReachableAsync(cancellationToken))
        {
            var command = ResolveLaunchCommand(
                CandidateDirectories(),
                OperatingSystem.IsWindows(),
                _options.IdleTimeout,
                sdkDirectory);
            using var startLock = ExclusiveFileLease.TryAcquire(DaemonStatePaths.StartLockFile);
            if (startLock is not null)
            {
                return await StartAsync(command, waited, cancellationToken);
            }

            ThrowIfWaitedTooLong(waited, DaemonStatePaths.StartLockFile);
            await Task.Delay(PollInterval, cancellationToken);
        }

        return true;
    }

    public async Task RequestStopAsync(string? instanceId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var pipe = DaemonPipes.CreateClient(DaemonStatePaths.PipeName);
            await ConnectAsync(pipe, cancellationToken);
            using var acknowledgement = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            acknowledgement.CancelAfter(AcknowledgementTimeout);
            using var reader = new StreamReader(pipe, NoBom, leaveOpen: true);
            await reader.ReadLineAsync(acknowledgement.Token);
            var request = new DaemonRpcRequest(
                DaemonRpcProtocol.CurrentVersion,
                Guid.NewGuid().ToString("N"),
                DaemonRpcProtocol.StopMethod,
                instanceId ?? string.Empty,
                JsonSerializer.SerializeToElement(new { }));
            await using var writer = new StreamWriter(pipe, NoBom, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(request, DaemonRpcJson.Options).AsMemory(),
                cancellationToken);
            await reader.ReadLineAsync(acknowledgement.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw EngineUnavailableException.AccessDenied(exception);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // No daemon answered, or it is already leaving. The engine lease decides what is next.
        }
    }

    private void ThrowIfWaitedTooLong(Stopwatch waited, string lockFile)
    {
        if (waited.Elapsed >= _options.EngineWaitLimit)
        {
            throw EngineUnavailableException.StillHeld(lockFile, _options.EngineWaitLimit);
        }
    }

    private async Task<bool> StartAsync(
        DaemonLaunchCommand command,
        Stopwatch waited,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaximumSpawnAttempts; attempt++)
        {
            // Another rt process may own the engine: a command running exclusively, or a daemon
            // finishing its last request. A new daemon could only start beside it, so wait.
            while (ExclusiveFileLease.IsHeld(DaemonStatePaths.EngineLockFile))
            {
                if (await IsPipeReachableAsync(cancellationToken))
                {
                    return true;
                }

                ThrowIfWaitedTooLong(waited, DaemonStatePaths.EngineLockFile);
                await Task.Delay(PollInterval, cancellationToken);
            }

            if (Spawn(command) is not { } process)
            {
                return false;
            }

            var exited = DrainProcessAsync(process);
            var starting = Stopwatch.StartNew();
            while (!exited.IsCompleted && starting.Elapsed < ReadinessTimeout)
            {
                if (await IsPipeReachableAsync(cancellationToken))
                {
                    return true;
                }

                await Task.Delay(PollInterval, cancellationToken);
            }

            if (!exited.IsCompleted)
            {
                return false;
            }
        }

        return await IsPipeReachableAsync(cancellationToken);
    }

    private static Process? Spawn(DaemonLaunchCommand command)
    {
        var startInfo = new ProcessStartInfo(command.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Never inherit the host's stdin (the MCP protocol pipe): see RepositoryTrustRegistry.RunGit.
            RedirectStandardInput = true,
            // The daemon outlives its caller, so it must not pin the caller's directory open.
            WorkingDirectory = DaemonStatePaths.Directory
        };
        foreach (var argument in command.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var ownHandles = StandardHandleInheritance.Suspend();
            return Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static DaemonLaunchCommand ResolveLaunchCommand(
        IReadOnlyList<string> directories,
        bool isWindows,
        TimeSpan idleTimeout,
        string? sdkDirectory = null)
    {
        string[] daemonArguments =
        [
            "--daemon-serve",
            "--idle-timeout-seconds",
            idleTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            .. sdkDirectory is null ? Array.Empty<string>() : [SdkDirectoryOption, sdkDirectory]
        ];

        foreach (var directory in directories)
        {
            var executable = Path.Combine(directory, isWindows ? "rt.exe" : "rt");
            if (File.Exists(executable))
            {
                return new DaemonLaunchCommand(executable, daemonArguments, directory);
            }
        }

        foreach (var directory in directories)
        {
            var assembly = Path.Combine(directory, "rt.dll");
            if (File.Exists(assembly) && RunsUnderDotnet(directory))
            {
                return new DaemonLaunchCommand("dotnet", [assembly, .. daemonArguments], directory);
            }
        }

        throw DaemonExecutableMissingException.LookedIn(directories);
    }

    /// <summary>The rt this host would run as the daemon, or null when there is none beside it.</summary>
    internal static DaemonLaunchCommand? FindDaemon()
    {
        try
        {
            return ResolveLaunchCommand(
                CandidateDirectories(), OperatingSystem.IsWindows(), DaemonLaunchOptions.DefaultIdleTimeout);
        }
        catch (DaemonExecutableMissingException)
        {
            return null;
        }
    }

    // A released single-file host unpacks itself elsewhere, so its base directory is not the
    // folder it was installed in. Its process path is.
    private static string[] CandidateDirectories() =>
        new[] { Path.GetDirectoryName(Environment.ProcessPath), AppContext.BaseDirectory }
            .Where(directory => !string.IsNullOrEmpty(directory))
            .Select(directory => Path.TrimEndingDirectorySeparator(directory!))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    // An unpacked self-contained rt.dll has no usable runtime configuration, and dotnet refuses it.
    private static bool RunsUnderDotnet(string directory)
    {
        var configuration = Path.Combine(directory, "rt.runtimeconfig.json");
        return File.Exists(configuration)
               && !File.ReadAllText(configuration).Contains(SelfContainedMarker, StringComparison.Ordinal);
    }

    internal static async Task<bool> IsPipeReachableAsync(CancellationToken cancellationToken = default)
    {
        await using var pipe = DaemonPipes.CreateClient(DaemonStatePaths.PipeName);
        try
        {
            await ConnectAsync(pipe, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw EngineUnavailableException.AccessDenied(exception);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task ConnectAsync(NamedPipeClientStream pipe, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ProbeTimeout);
        await pipe.ConnectAsync(deadline.Token);
    }

    private static async Task DrainProcessAsync(Process process)
    {
        using (process)
        {
            try
            {
                await Task.WhenAll(
                    process.StandardOutput.ReadToEndAsync(),
                    process.StandardError.ReadToEndAsync(),
                    process.WaitForExitAsync());
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                // Recovery decides availability; detached process observation is best effort.
            }
        }
    }
}
