// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>A second Jobs worker on the raw-SQL PostgreSQL store, in a process of its own.</summary>
internal static class CancellationWorker
{
    public const string ConnectionVariable = "HEADLESS_JOBS_CANCELLATION_SMOKE_CONNECTION";
    public const string JobVariable = "HEADLESS_JOBS_CANCELLATION_SMOKE_JOB";
    public const string FunctionName = "tests.cancellation-process-smoke";

    public static void RunIfRequested()
    {
        if (
            Environment.GetEnvironmentVariable(ConnectionVariable) is not { Length: > 0 } connectionString
            || !Guid.TryParse(Environment.GetEnvironmentVariable(JobVariable), out var jobId)
        )
        {
            return;
        }

#pragma warning disable VSTHRD002, MA0045 // A startup hook is synchronous, and the process ends when the worker does.
        var exitCode = _RunAsync(connectionString, jobId).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, MA0045
        Environment.Exit(exitCode);
    }

    private static async Task<int> _RunAsync(string connectionString, Guid jobId)
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddHeadlessHostIdentity(options => options.HostName = "cancellation-process-worker");
        builder.Services.AddHeadlessCoordination(setup =>
        {
            setup.UsePostgreSql(connectionString);
            setup.ConfigureOptions(options =>
            {
                options.ClusterName = "jobs-it";
                // The steady timings of the Jobs harness: no node dies in this test, and on a threshold of about a
                // second one heartbeat stalled by a busy database ends this node's membership and fails its start.
                options.HeartbeatInterval = TimeSpan.FromMilliseconds(500);
                options.SuspicionThreshold = TimeSpan.FromSeconds(15);
                options.DeadThreshold = TimeSpan.FromSeconds(30);
                options.DeadRetentionWindow = TimeSpan.FromSeconds(30);
            });
        });
        builder.Services.AddModule<CancellationWorkerModule>();
        builder.Services.AddHeadlessJobs(options =>
        {
            options.ConfigureScheduler(scheduler =>
            {
                scheduler.LeaseDuration = TimeSpan.FromSeconds(3);
                scheduler.LeaseRenewalInterval = TimeSpan.FromMilliseconds(500);
                scheduler.CancellationObservationInterval = TimeSpan.FromMilliseconds(100);
                scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100);
            });
            options.UsePostgreSql(connectionString);
        });

        builder.Services.AddDeployStepsOnStartup();
        using var host = builder.Build();
        // Ends a child whose test process died. It covers the host's start as well, which takes most of 20 seconds on a
        // busy machine, so it is far longer than the cancellation it waits for.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await host.StartAsync(timeout.Token).ConfigureAwait(false);
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            await Console.Out.WriteLineAsync("HOST_READY").ConfigureAwait(false);
            await Console.Out.FlushAsync(timeout.Token).ConfigureAwait(false);

            while (!timeout.IsCancellationRequested)
            {
                if (
                    await persistence.GetTimeJobByIdAsync(jobId, timeout.Token).ConfigureAwait(false) is
                    { Status: JobStatus.Cancelled }
                )
                {
                    await Console.Out.WriteLineAsync("OBSERVED").ConfigureAwait(false);
                    await Console.Out.FlushAsync(timeout.Token).ConfigureAwait(false);
                    return 0;
                }

                // real-wait: the parent process drives the cancellation through the database, which signals nothing here.
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally
        {
            await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return 2;
    }
}

internal sealed partial class CancellationWorkerModule : IModule;

[Job(CancellationWorker.FunctionName, FailurePolicy = typeof(NoRetryFailurePolicy))]
internal sealed class CancellationProcessJob : IJob
{
    public async ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        _ = context;
        await Console.Out.WriteLineAsync("USER_CODE".AsMemory(), cancellationToken).ConfigureAwait(false);
        await Console.Out.FlushAsync(cancellationToken).ConfigureAwait(false);
        // real-wait: the job must still be running when the cancellation reaches it.
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}
