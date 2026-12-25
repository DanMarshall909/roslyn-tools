using System.CommandLine;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

/// <summary>
/// A command for daemon operations.
/// </summary>
internal static class DaemonCommand
{
    /// <summary>
    /// A method to build a daemon command.
    /// </summary>
    internal static Command Build()
    {
        var cmd = new Command(
            "daemon",
            "Manage the background daemon that holds the one loaded workspace (opt out with "
            + $"daemon.enabled=false in host configuration or {DaemonRuntime.ExperimentEnvironmentVariable}=0)");
        cmd.Subcommands.Add(BuildStart());
        cmd.Subcommands.Add(BuildStop());
        cmd.Subcommands.Add(BuildStatus());
        cmd.Subcommands.Add(BuildLogs());
        return cmd;
    }

    private static Command BuildStart()
    {
        var cmd = new Command("start", "Start the daemon and wait until it accepts requests");
        cmd.SetHandler(async context =>
        {
            var outcome = await Resolve<DaemonClient>(context).StartAsync(context.GetCancellationToken());
            if (outcome == DaemonStartOutcome.Failed)
            {
                RtLog.Error("The daemon did not start. See `rt maintainer daemon logs`.");
                context.ExitCode = 1;
                return;
            }

            var summary = outcome == DaemonStartOutcome.Ready ? "Daemon ready" : "Daemon already running";
            if (Resolve<IDaemonProbe>(context).FindDaemon() is { } daemon)
            {
                RtLog.Info("{Summary} (PID {Pid}).", summary, daemon.Pid);
            }
            else
            {
                RtLog.Info("{Summary}.", summary);
            }
        });
        return cmd;
    }

    private static Command BuildStop()
    {
        var cmd = new Command("stop", "Let the daemon finish its current work, then stop it");
        cmd.SetHandler(async context =>
        {
            switch (await Resolve<DaemonClient>(context).StopAsync(context.GetCancellationToken()))
            {
                case DaemonStopOutcome.NotRunning:
                    RtLog.Info("No daemon running.");
                    break;
                case DaemonStopOutcome.EngineInUse:
                    RtLog.Info("No daemon running. Another rt command is using the engine.");
                    break;
                case DaemonStopOutcome.Stopped:
                    RtLog.Info("Daemon stopped.");
                    break;
                case DaemonStopOutcome.Killed:
                    RtLog.Warning("The daemon did not answer, so its process was ended.");
                    break;
                case DaemonStopOutcome.Unresponsive:
                    RtLog.Error("The daemon did not answer and its process could not be ended.");
                    context.ExitCode = 1;
                    break;
            }
        });
        return cmd;
    }

    private static Command BuildStatus()
    {
        var cmd = new Command("status", "Show daemon status");
        cmd.SetHandler(async context =>
        {
            var probe = Resolve<IDaemonProbe>(context);
            var isReachable = await probe.IsReachableAsync(context.GetCancellationToken());
            if (!isReachable && !probe.IsEngineHeld())
            {
                RtLog.Info("Daemon:   STOPPED");
                return;
            }

            RtLog.Info(
                "Daemon:   {Status}",
                isReachable
                    ? "RUNNING"
                    : "NOT ACCEPTING REQUESTS (starting, stopping, or another rt command is using the engine)");
            if (probe.FindDaemon() is not { } daemon)
            {
                return;
            }

            var uptime = DateTimeOffset.UtcNow - daemon.StartedAt;
            RtLog.Info("PID:      {Pid}", daemon.Pid);
            RtLog.Info("Pipe:     {Pipe}", DaemonEncoding.DisplayPipePath(daemon.PipeName));
            RtLog.Info("Uptime:   {Hours}h {Minutes}m {Seconds}s", (int)uptime.TotalHours, uptime.Minutes,
                uptime.Seconds);
            RtLog.Info("Version:  {Version}", daemon.RtVersion);
        });
        return cmd;
    }

    private static Command BuildLogs()
    {
        var cmd = new Command("logs", "Print the daemon activity log");
        cmd.SetHandler(() =>
        {
            if (!File.Exists(DaemonState.LogFile))
            {
                RtLog.Info("No daemon log found.");
                return;
            }

            using var fs = new FileStream(DaemonState.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            RtConsole.Write(RtOutputContext.Result, reader.ReadToEnd());
        });
        return cmd;
    }

    private static T Resolve<T>(RtInvocationContext context)
        where T : notnull =>
        (context.Services ?? throw new InvalidOperationException("Daemon commands need the rt host services."))
        .GetRequiredService<T>();
}
