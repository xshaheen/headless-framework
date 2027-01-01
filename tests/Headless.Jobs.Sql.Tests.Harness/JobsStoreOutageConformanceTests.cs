// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>Adds a store outage to the provider-neutral Jobs fixture.</summary>
public interface IJobsStoreOutageFixture : IJobsCoordinationFixture
{
    /// <summary>
    /// Takes the fixture's own database offline, dropping every open connection and refusing new ones, or brings it
    /// back. The server keeps running, so the fixtures that share it are not affected.
    /// </summary>
    Task SetStoreOnlineAsync(bool online, CancellationToken cancellationToken);
}

/// <summary>
/// A host configured with <see cref="MembershipLostBehavior.Rejoin"/> loses its database for longer than
/// <see cref="CoordinationOptions.DeadThreshold"/>, then gets it back.
/// </summary>
public abstract class JobsStoreOutageConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsStoreOutageFixture
{
    // Long enough that a beat a loaded database stalls does not fence the node before the outage starts.
    private static readonly TimeSpan _DeadThreshold = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _PollInterval = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task host_rejoins_after_an_outage_longer_than_the_dead_threshold_and_resumes_its_jobs()
    {
        var ct = AbortToken;
        var heldId = Guid.NewGuid();
        var dueDuringOutageId = Guid.NewGuid();
        var dueAfterOutageId = Guid.NewGuid();
        OutageJobsModule.HoldFirstRun(heldId);

        await using var host = await fixture.StartHostAsync(
            "node-a",
            lostBehavior: MembershipLostBehavior.Rejoin,
            // The interrupted run is reclaimed only once its lease lapses, so the default five minutes would stall the test.
            leaseDuration: TimeSpan.FromSeconds(15),
            configureJobs: static jobs =>
                jobs.AddModule<OutageJobsModule>()
                    .ConfigureScheduler(static scheduler =>
                        scheduler.FallbackIntervalChecker = TimeSpan.FromSeconds(1)
                    ),
            runBackgroundServices: true,
            configureServices: static services =>
                services.PostConfigure<CoordinationOptions>(static options =>
                {
                    options.SuspicionThreshold = _DeadThreshold / 2;
                    options.DeadThreshold = _DeadThreshold;
                    options.DeadRetentionWindow = _DeadThreshold;
                    options.SelfFenceMargin = TimeSpan.FromSeconds(1);
                }),
            cancellationToken: ct
        );
        var membership = host.Membership;
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var first = await membership.WaitForRegistrationAsync(ct);
        var firstLostToken = membership.LocalMembershipLostToken;

        await _EnqueueAsync(host, heldId, TimeSpan.Zero, ct);
        await OutageJobsModule.Started(heldId).WaitAsync(_WaitBudget, ct);
        await _EnqueueAsync(host, dueDuringOutageId, TimeSpan.FromSeconds(3), ct);

        // when: the store is unreachable for longer than the dead threshold
        // wall-clock: the outage must outlast the dead threshold on the store's own clock
        var outageStart = TimeProvider.System.GetTimestamp();
        await fixture.SetStoreOnlineAsync(online: false, ct);
        try
        {
            await Eventually.UntilAsync(
                () => firstLostToken.IsCancellationRequested,
                _WaitBudget,
                _PollInterval,
                cancellationToken: ct
            );
            await OutageJobsModule.Cancelled(heldId).WaitAsync(_WaitBudget, ct);
            membership.Identity.Should().BeNull("a node that cannot reach its store fences itself");

            var remaining = _DeadThreshold + TimeSpan.FromSeconds(1) - TimeProvider.System.GetElapsedTime(outageStart);
            if (remaining > TimeSpan.Zero)
            {
                // real-wait: the store's own clock ages the incarnation past its dead threshold; no fake clock moves it
                await Task.Delay(remaining, ct);
            }

            lifetime.ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            await fixture.SetStoreOnlineAsync(online: true, CancellationToken.None);
        }

        // then: the same process is a member again under a higher incarnation, and the old one stays dead
        var second = await membership.WaitForRegistrationAsync(ct).AsTask().WaitAsync(_WaitBudget, ct);
        await _EnqueueAsync(host, dueAfterOutageId, TimeSpan.FromSeconds(1), ct);

        second.NodeId.Should().Be(first.NodeId);
        second.Incarnation.Value.Should().BeGreaterThan(first.Incarnation.Value);
        (await membership.IsAliveAsync(second, ct)).Should().BeTrue();
        (await membership.IsAliveAsync(first, ct)).Should().BeFalse();
        var store = host.Services.GetRequiredService<IMembershipStore>();
        (await store.HeartbeatAsync(new MembershipHeartbeatRequest { Identity = first }, ct)).Should().BeFalse();

        // then: work due during and after the outage runs once, and the interrupted run is reclaimed once
        foreach (var id in (Guid[])[heldId, dueDuringOutageId, dueAfterOutageId])
        {
            await Eventually.UntilAsync(
                async token =>
                    (await host.Persistence.GetTimeJobByIdAsync(id, token))?.Status
                        is JobStatus.Succeeded
                            or JobStatus.DueDone,
                _WaitBudget,
                _PollInterval,
                cancellationToken: ct
            );
        }

        OutageJobsModule.Runs(dueDuringOutageId).Should().Be(1);
        OutageJobsModule.Runs(dueAfterOutageId).Should().Be(1);
        OutageJobsModule.Runs(heldId).Should().Be(2, "the run the outage interrupted is retried once");
        (await host.Persistence.GetTimeJobByIdAsync(heldId, ct))!.RetryCount.Should().Be(1);

        lifetime.ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        membership.Identity.Should().Be(second);
        membership.LocalMembershipLostToken.IsCancellationRequested.Should().BeFalse();
    }

    private static async Task _EnqueueAsync(StartedJobsHost host, Guid id, TimeSpan dueIn, CancellationToken ct)
    {
        await host.Persistence.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = id,
                    Function = OutageJobsModule.FunctionName,
                    // wall-clock: the store compares the due time with its own clock
                    ScheduledAt = DateTimeOffset.UtcNow + dueIn,
                    Retries = 3,
                    OnNodeDeath = NodeDeathPolicy.Retry,
                },
            ],
            ct
        );
    }
}

/// <summary>
/// One time-job function that counts its runs. A held job's first run waits until it is cancelled; every other run
/// succeeds at once. State is keyed by job id, so parallel scenarios never share it.
/// </summary>
public sealed class OutageJobsModule : IJobsModule
{
    public const string FunctionName = "Store_Outage_Sample";

    private static readonly ConcurrentDictionary<Guid, int> _Runs = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _Held = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _Cancelled = new();

    private OutageJobsModule() { }

    public static void HoldFirstRun(Guid jobId)
    {
        _Cancelled[jobId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _Held[jobId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Completes when the first run of a held job starts.</summary>
    public static Task Started(Guid jobId) => _Held[jobId].Task;

    /// <summary>Completes when the first run of a held job sees its token cancelled.</summary>
    public static Task Cancelled(Guid jobId) => _Cancelled[jobId].Task;

    public static int Runs(Guid jobId) => _Runs.GetValueOrDefault(jobId);

    private static async Task _RunAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var run = _Runs.AddOrUpdate(jobId, 1, static (_, count) => count + 1);
        if (run == 1 && _Held.TryGetValue(jobId, out var started))
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Not a callback on the token: callbacks run newest first, so the delay above could end this method and
                // remove the callback before it ran.
                _Cancelled[jobId].TrySetResult();
                throw;
            }
        }
    }

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [FunctionName] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, context, cancellationToken) =>
                    {
                        await _RunAsync(context.Id, cancellationToken);
                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(OutageJob),
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [FunctionName] = new(FunctionName, null, string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class OutageJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
