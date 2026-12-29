using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

/// <summary>
/// The server for daemon communication.
/// </summary>
internal static class DaemonServer
{
    internal static string PipeName => DaemonTransport.PipeName;

    internal const int EngineBusyExitCode = 3;
    private static ExclusiveFileLease? _engineLease;

    internal static TimeSpan? ParseIdleTimeout(string[] args)
    {
        const string option = "--idle-timeout-seconds";
        for (var index = 1; index < args.Length; index++)
        {
            if (!string.Equals(args[index], option, StringComparison.Ordinal))
                continue;

            if (index + 1 >= args.Length
                || !double.TryParse(
                    args[index + 1],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var seconds)
                || seconds <= 0)
                throw new ArgumentException($"{option} requires a positive number.");

            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    internal static string ParseSdkDirectory(string[] args)
    {
        var index = Array.IndexOf(args, DaemonLauncher.SdkDirectoryOption);
        return index >= 0 && index + 1 < args.Length
            ? Path.GetFullPath(args[index + 1])
            : Environment.CurrentDirectory;
    }

    /// <summary>
    ///     Runs the one daemon until it is asked to stop or stays idle. Returns
    ///     <see cref="EngineBusyExitCode" /> without loading anything when another rt process
    ///     already owns the engine.
    /// </summary>
    internal static async Task<int> RunAsync(TimeSpan? idleTimeout = null, string? sdkDirectory = null)
    {
        Directory.CreateDirectory(DaemonState.StateDir);

        // Open the log file FIRST. The daemon process is spawned with CreateNoWindow=true
        // so Console.Out/Error go nowhere — the log file is the only durable record of
        // init failures and normal lifecycle events. FileShare.ReadWrite so `rt daemon logs`
        // (and a tail tool) can read while we hold it, and a competing daemon can also append
        // cleanly without locking us out.
        var logStream = new FileStream(DaemonState.LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await using var logWriter = new StreamWriter(logStream, Encoding.UTF8) { AutoFlush = true };
        var log = TextWriter.Synchronized(logWriter);
        await log.WriteLineAsync($"[{Now()}] daemon starting PID {Environment.ProcessId}");

        // Before anything slow: until this returns, a signal meant for the starter also ends the daemon.
        if (DaemonSession.LeaveStarter() is { } reason)
        {
            await log.WriteLineAsync($"[{Now()}] could not start a session of its own: {reason}");
        }

        // Read now: an update may replace these files while this process still runs the old ones.
        var build = DaemonBuild.Installed();

        // Held until the process exits, not until this method returns: loaded workspaces are
        // only certainly gone when the operating system has taken the process back.
        _engineLease = ExclusiveFileLease.TryAcquire(DaemonStatePaths.EngineLockFile);
        if (_engineLease is null)
        {
            await log.WriteLineAsync($"[{Now()}] another rt process owns the engine; exiting.");
            return EngineBusyExitCode;
        }

        using var cts = new CancellationTokenSource();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TryCancel(cts);
        RtConsole.AddCancelKeyPressHandler((_, e) =>
        {
            e.Cancel = true;
            TryCancel(cts);
        });

        // Initialize MSBuild and DI before the pipe exists: a client that can connect may rely
        // on the daemon being ready.
        IHost host;
        try
        {
            var registeredInstance = MsBuildBootstrap.RegisterForDaemon(sdkDirectory ?? Environment.CurrentDirectory);
            var registeredIdentity = MsBuildInstanceIdentity.From(registeredInstance);
            host = Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    DaemonHostServiceRegistration.RegisterServices(services, registeredIdentity);
                })
                .Build();
        }
        catch (Exception ex)
        {
            await log.WriteLineAsync($"[{Now()}] FATAL initializing services: {ex}");
            return 1;
        }

        using (host)
        {
            using var server = new DaemonConnectionServer(
                PipeName,
                host.Services.GetRequiredService<DaemonCommandDispatcher>(),
                log,
                idleTimeout,
                build);
            await server.RunAsync(
                () =>
                {
                    DaemonState.Write(new DaemonStateFile(
                        Environment.ProcessId,
                        PipeName,
                        null,
                        null,
                        false,
                        null,
                        DateTimeOffset.UtcNow,
                        build ?? "unknown"));
                    log.WriteLine($"[{Now()}] daemon ready");
                },
                cts.Token);
        }

        await log.WriteLineAsync($"[{Now()}] daemon stopped");
        DaemonState.Remove();
        return 0;
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The server has already returned.
        }
    }

    internal static string Now()
    {
        return DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture);
    }
}
