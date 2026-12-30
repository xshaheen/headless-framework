// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.Hosting;

/// <summary>Runs a Headless host from its entry point, or answers a command about it instead.</summary>
public static class HeadlessHostRunExtensions
{
    // Where an exception was first thrown, relative to the host starting to stop.
    private static readonly object _ThrownBeforeStopping = new();
    private static readonly object _ThrownWhileStopping = new();

    extension(IHost host)
    {
        /// <summary>
        /// Runs the host until shutdown, or answers a command about it without starting it: when the first argument is
        /// <c>describe</c>, prints the host manifest as JSON to standard output; when it is <c>check</c>, runs the
        /// host's health checks once and prints one line per check; when it is <c>resources</c>, provisions, verifies,
        /// purges, deletes, or lists the host's provisioned resources and prints one line per resource; when it is
        /// <c>seed</c>, runs, verifies, or lists the host's seeders and prints one line per seeder; when it is
        /// <c>deploy</c>, runs <c>resources provision</c> and then <c>seed</c>; when it names a verb registered with
        /// <c>AddHostCommand</c>, runs that <see cref="IHostCommand" />.
        /// </summary>
        /// <param name="args">
        /// The process arguments. Any first argument other than <c>describe</c>, <c>check</c>, <c>resources</c>,
        /// <c>seed</c>, <c>deploy</c>, or a registered verb runs the host.
        /// </param>
        /// <param name="cancellationToken">Stops the host, or abandons the command.</param>
        /// <returns>
        /// The process exit code, one of <see cref="HostCommandExitCodes" />: 0 on success; 1 when startup validation
        /// fails, when a command fails or throws, when a health check reports <see cref="HealthStatus.Unhealthy" />,
        /// when a resource or a seeder fails or times out, or when a <see cref="BackgroundService" /> faulted while the
        /// host ran; 2 when a command's arguments are invalid or match nothing.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Call it from <c>Program.cs</c> in place of <c>RunAsync</c>: <c>return await app.RunHeadlessAsync(args);</c>.
        /// Only the host's own entry point sees its real configuration sources, so every command sees the configuration
        /// the host would run with.
        /// </para>
        /// <para>
        /// Every command is an <see cref="IHostCommand" /> and runs the same way. Its arguments are parsed first against
        /// its <see cref="HostCommandSyntax" />: invalid arguments print the error and the usage to standard error and
        /// exit 2, and <c>-h</c> or <c>--help</c> prints the usage and exits 0, both before anything else runs. Then
        /// the startup validation a real start runs: options marked <c>ValidateOnStart</c>, then every
        /// <see cref="IHeadlessStartupValidator" />. Then the command, in a new scope. A failure in either prints
        /// <c>&lt;verb&gt; failed: &lt;message&gt;</c> to standard error and exits 1. None starts a hosted service.
        /// </para>
        /// <para>
        /// Standard output carries only the command's result; console logging written meanwhile goes to standard error.
        /// That redirect needs a host built with <c>HostApplicationBuilder</c> or <c>WebApplicationBuilder</c>: on a
        /// host built with <c>Host.CreateDefaultBuilder</c>, the Microsoft console logger keeps the standard output it
        /// captured at build time, so its log lines can still reach standard output.
        /// </para>
        /// <para>
        /// <c>resources</c> takes a required subcommand (<c>provision</c>, <c>verify</c>, <c>purge</c>, <c>delete</c>,
        /// <c>status</c>, or <c>list</c>), <c>--kind</c> and <c>--name</c> filters, an optional <c>--timeout</c> in
        /// seconds for the whole run (none by default, so each resource's own timeouts govern), and <c>--force</c>,
        /// which <c>purge</c> and <c>delete</c> need outside the destructive environments. See
        /// <see cref="IResourceProvisioner" />.
        /// </para>
        /// <para>
        /// <c>seed</c> runs every seeder in dependency order, <c>verify</c>s that the stores hold what the code declares,
        /// or <c>list</c>s them, with <c>--name</c> filters and a <c>--timeout</c> in seconds (default 300); a failed
        /// seeder stops the run. See <see cref="ISeeder" />.
        /// </para>
        /// <para>
        /// <c>describe</c>, <c>check</c>, and <c>deploy</c> take no arguments. <c>deploy</c> provisions every
        /// resource, then runs every seeder, and stops at the first step that fails, so a deployment needs one step
        /// instead of two.
        /// </para>
        /// <para>
        /// <c>check</c> skips every check tagged <see cref="HeadlessHealthCheckTags.HostState" />, because those report
        /// the state of a running host and a host that was never started always fails them. A
        /// <see cref="HealthStatus.Degraded" /> check does not fail the command.
        /// </para>
        /// <para>
        /// A normal run starts the host as <c>RunAsync</c> does: hosted services are built only after the startup
        /// validation of options. Like <c>RunAsync</c>, it disposes the host in every mode.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="args" /> is <see langword="null" />.</exception>
        public async Task<int> RunHeadlessAsync(string[] args, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(host);
            Argument.IsNotNull(args);

            if (args.Length > 0 && HostCommandRunner.Find(host.Services, args[0]) is { } command)
            {
                return await _RunCommandAsync(host, command, args[1..], cancellationToken).ConfigureAwait(false);
            }

            // A background service's fault stops the host (or, when the host ignores such faults, leaves a dead
            // component) but lets the process end normally, so without counting faults a crash reads as a clean exit to
            // an orchestrator. This does what RunAsync does, start then wait then dispose, to read the services between
            // the two: the host validates its options before it builds them, so reading them sooner would replace the
            // validation report with a constructor's own exception and build them for a start that is aborted.
            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            var faulted = new List<BackgroundService>();
            var starting = true;

            // A stop requested while the host is still starting also cancels the token the host passed each
            // StartAsync, and that cancellation can run, and fault a service, before the count below. A fault the
            // stop caused is always thrown after ApplicationStopping or the caller's token reports cancellation, which
            // happens before any of their callbacks run, so where an exception was first thrown tells the stop's
            // faults apart whatever order the callbacks run in. The caller's token needs its own check: while the host
            // starts, cancelling it does not cancel ApplicationStopping. Throws before the stop are remembered while the host starts, because the count
            // waits for the start to finish and a fault rethrown meanwhile must not read as the stop's. Recording ends
            // at the count, so the process-wide event does no work while the host runs.
            var firstThrown = new ConditionalWeakTable<Exception, object>();

            void recordThrown(object? sender, FirstChanceExceptionEventArgs e)
            {
                if (lifetime.ApplicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    firstThrown.TryAdd(e.Exception, _ThrownWhileStopping);
                }
                else if (Volatile.Read(ref starting))
                {
                    firstThrown.TryAdd(e.Exception, _ThrownBeforeStopping);
                }
            }

            AppDomain.CurrentDomain.FirstChanceException += recordThrown;

            try
            {
                // A failed start escapes as it does from RunAsync, and no hosted service is read after it: the host may
                // not have built them.
                await host.StartAsync(cancellationToken).ConfigureAwait(false);

                var backgroundServices = host
                    .Services.GetServices<IHostedService>()
                    .OfType<BackgroundService>()
                    .ToList();

                // Counted when the host starts stopping, not after: a service that throws while it shuts down (a
                // disposed client, say) must not turn a clean rollout into a failed exit. Register runs the callback at
                // once when a fault or a stop request already stopped the host while it was starting.
                var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var stopping = lifetime.ApplicationStopping.Register(() =>
                {
                    try
                    {
                        faulted.AddRange(
                            backgroundServices.Where(s =>
                                s.ExecuteTask is { IsFaulted: true } task
                                && !task.Exception!.InnerExceptions.All(ex =>
                                    firstThrown.TryGetValue(ex, out var thrown) && thrown == _ThrownWhileStopping
                                )
                            )
                        );

                        // Unsubscribed only after the count: a service the stop faults on another thread can throw
                        // while this callback runs, and an exception thrown between an earlier unsubscribe and the
                        // count would fault its task unrecorded and read as a running fault.
                        AppDomain.CurrentDomain.FirstChanceException -= recordThrown;
                    }
                    finally
                    {
                        counted.TrySetResult();
                    }
                });

                // Cleared only once the callback is registered, or has already run: a fault thrown before the stop
                // stays remembered until then.
                Volatile.Write(ref starting, false);

                await using (stopping.ConfigureAwait(false))
                {
                    // Not WaitForShutdownAsync: its own ApplicationStopping wait is independent of the count, so the
                    // stop could rethrow a fault while the count still runs, and that rethrow would read as a fault the
                    // stop caused. Stopping here, after the count, does not depend on how the host orders the two.
                    var callerStop = cancellationToken.Register(
                        static state => ((IHostApplicationLifetime)state!).StopApplication(),
                        lifetime
                    );

                    await using (callerStop.ConfigureAwait(false))
                    {
                        await counted.Task.ConfigureAwait(false);

                        try
                        {
                            // The caller's token asked for the stop, so it must not cut the stop short.
                            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        // The host rethrows a background service's fault when it stops. The count above already decided
                        // whether that fault fails the run, so only a fault from elsewhere escapes.
                        catch (Exception exception) when (_IsBackgroundServiceFault(exception, backgroundServices))
                        {
                            // Reported through the exit code and the line written below.
                        }
                    }
                }
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= recordThrown;
                await _DisposeAsync(host).ConfigureAwait(false);
            }

            foreach (var service in faulted)
            {
                // The host has already stopped, and the token that stopped it may be the caller's: the report must
                // still reach the log, so it does not take that token.
                await Console
                    .Error.WriteLineAsync(
                        $"Host stopped: {service.GetType().Name} failed: "
                            + service.ExecuteTask!.Exception!.GetBaseException().Message,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }

            return faulted.Count == 0 ? 0 : 1;
        }
    }

    private static bool _IsBackgroundServiceFault(Exception exception, List<BackgroundService> backgroundServices)
    {
        // Matched by reference before any unwrapping: a service that throws an AggregateException itself (several
        // processors failing at once, say) faults with that aggregate, and the host rethrows it as it is.
        if (backgroundServices.Exists(s => s.ExecuteTask?.Exception?.InnerExceptions.Contains(exception) == true))
        {
            return true;
        }

        // The host wraps several services' faults in one aggregate. An empty one wraps no fault, and one that also
        // carries a failure from elsewhere (a hosted service's StopAsync, say) must still escape.
        return exception is AggregateException { InnerExceptions.Count: > 0 } aggregate
            && aggregate.InnerExceptions.All(inner => _IsBackgroundServiceFault(inner, backgroundServices));
    }

    // Runs one command with standard output reserved for its result, then disposes the host.
    private static async Task<int> _RunCommandAsync(
        IHost host,
        HostCommandRegistration command,
        string[] args,
        CancellationToken cancellationToken
    )
    {
        var stdout = Console.Out;
        var stderr = Console.Error;

        // Console sinks that look the writer up on each write follow this swap. The Microsoft
        // console logger captured stdout when the host was built, so it is moved by its error threshold instead.
        Console.SetOut(stderr);

        try
        {
            if (!_RouteConsoleLoggerToStandardError(host.Services))
            {
                // Said before anything is printed, so an operator piping the output to a parser learns why it may break.
                await stderr
                    .WriteLineAsync(
                        "Warning: this host's console logger cannot be moved off standard output (a Host.CreateDefaultBuilder "
                            + "host), so log lines may precede the command's output. Build the host with "
                            + "Host.CreateApplicationBuilder or WebApplication.CreateBuilder, or turn console logging off "
                            + "for the command.",
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            return await HostCommandRunner
                .RunAsync(command, args, host.Services, stdout, stderr, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            // Disposing flushes queued log lines while console output still points at stderr.
            await _DisposeAsync(host).ConfigureAwait(false);
            Console.SetOut(stdout);
        }
    }

    // Returns false when a Microsoft console logger keeps writing to standard output.
    private static bool _RouteConsoleLoggerToStandardError(IServiceProvider services)
    {
        // The Microsoft console logger's error threshold is the only switch that moves its lines off the stdout writer
        // it holds, and the logger reloads that threshold from configuration. Hosts from HostApplicationBuilder and
        // WebApplicationBuilder expose a configuration that still accepts sources; the last source added wins, and the
        // host never runs afterwards, so the override reaches nothing but the command run.
        if (services.GetService<IConfiguration>() is IConfigurationBuilder configuration)
        {
            configuration.AddInMemoryCollection([new("Logging:Console:LogToStandardErrorThreshold", "Trace")]);

            return true;
        }

        // Matched by name: Headless.Hosting does not reference the console logger package, and needs only to know it is there.
        return !services
            .GetServices<ILoggerProvider>()
            .Any(static provider =>
                string.Equals(
                    provider.GetType().FullName,
                    "Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider",
                    StringComparison.Ordinal
                )
            );
    }

    private static async Task _DisposeAsync(IHost host)
    {
        if (host is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            host.Dispose();
        }
    }
}
