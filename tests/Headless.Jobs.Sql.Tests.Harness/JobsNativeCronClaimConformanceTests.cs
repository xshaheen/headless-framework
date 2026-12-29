// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public abstract class JobsNativeCronClaimConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly DateTimeOffset _ScheduledAt = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

    protected async Task VerifyCronClaimBatchesReadsAndReturnsStoredStateAsync(
        int existingCount,
        bool reclaimExpiredOwner
    )
    {
        var ct = AbortToken;
        var capture = new ClaimReadCapture();
        var leaseDuration = TimeSpan.FromSeconds(30);
        // Steady membership: the expired owner is a row stamp, not a node, so nothing here waits for a node to die, and
        // the second-scale profile would let one heartbeat stalled by a loaded database fence this node, after which
        // the claim has no owner identity and returns nothing.
        await using var host = await fixture.StartHostAsync(
            "native-cron-batch",
            timeProvider: await fixture.CreateSkewedNodeClockAsync(TimeSpan.FromHours(-1), ct),
            leaseDuration: leaseDuration,
            interceptor: capture,
            cancellationToken: ct
        );

        const int batchSize = 8;
        var provider = host.Persistence;
        await using var db = await host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);
        List<JobManagerDispatchContext> dispatches = [];
        List<Guid> existingIds = [];
        for (var index = 0; index < batchSize; index++)
        {
            var definition = new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "snapshot.original",
                ContractVersion = "1",
                Request = [1, 2, 3],
                CorrelationId = "original-root",
                CausationId = "original-cause",
                Expression = "* * * * *",
            };
            await provider.InsertCronJobsAsync([definition], ct);
            NextCronOccurrence? next = null;
            if (index < existingCount)
            {
                var occurrence = new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = definition.Id,
                    ScheduledAt = _ScheduledAt,
                };
                await provider.InsertCronJobOccurrencesAsync([occurrence], ct);
                existingIds.Add(occurrence.Id);
                next = new NextCronOccurrence(occurrence.Id, occurrence.CreatedAt);
            }

            // Existing occurrences retain the old contract; new ones must capture the current definition.
            definition.Function = "snapshot.updated";
            definition.ContractVersion = "2";
            definition.Request = [4, 5, 6];
            await provider.UpdateCronJobsAsync([definition], ct);
            dispatches.Add(
                new JobManagerDispatchContext(definition.Id)
                {
                    FunctionName = definition.Function,
                    Expression = definition.Expression,
                    ScheduleRevision = definition.ScheduleRevision,
                    OnNodeDeath = NodeDeathPolicy.Retry,
                    NextCronOccurrence = next,
                }
            );
        }

        // Public definition updates preserve lineage. Seed distinct stored values to detect read-through
        // of the definition instead of the existing occurrence's snapshot.
        await db.Set<CronJobEntity>()
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.CorrelationId, "updated-root")
                        .SetProperty(x => x.CausationId, "updated-cause"),
                ct
            );

        var previousStatus = reclaimExpiredOwner ? JobStatus.Queued : JobStatus.Idle;
        var previousLease = reclaimExpiredOwner
            ? new RowLeaseSnapshot(1, RowLeaseState.Active, FixedInstants.LongPast, "expired-owner@1", 0)
            : default;
        await db.Set<CronJobOccurrenceEntity>()
            .Where(x => existingIds.Contains(x.Id))
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.Status, previousStatus)
                        .SetProperty(x => x.Lease.Generation, previousLease.Generation)
                        .SetProperty(x => x.Lease.State, previousLease.State)
                        .SetProperty(x => x.Lease.ExpiresAt, previousLease.ExpiresAt)
                        .SetProperty(x => x.Lease.Holder, previousLease.Holder)
                        .SetProperty(x => x.RetryCount, 3),
                ct
            );

        CronJobOccurrenceEntity[] claims;
        using (capture.Window())
        {
            claims = await provider.QueueCronJobOccurrencesAsync((_ScheduledAt, [.. dispatches]), ct).ToArrayAsync(ct);
        }

        // One batched definition read for the new occurrences, one batched readback, and one batched definition read
        // for the rows read back, whatever the batch size.
        capture.Commands.Should().HaveCount(existingCount == batchSize ? 2 : 3);
        capture
            .Commands.Count(sql => sql.Contains(fixture.JobsTable("CronJobOccurrences"), StringComparison.Ordinal))
            .Should()
            .Be(1);
        claims.Should().HaveCount(batchSize);
        claims.Should().Equal(dispatches, (claim, dispatch) => claim.CronJobId == dispatch.Id);

        var stored = await db.Set<CronJobOccurrenceEntity>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        foreach (var claim in claims)
        {
            var existing = existingIds.Contains(claim.Id);
            claim.Should().BeEquivalentTo(stored[claim.Id], options => options.Excluding(x => x.CronJob));
            claim.Status.Should().Be(JobStatus.Queued);
            claim.Lease.State.Should().Be(RowLeaseState.Active);
            claim.Lease.Holder.Should().Contain("/native-cron-batch@");
            claim.Lease.ExpiresAt.Should().Be(claim.UpdatedAt.Add(leaseDuration));
            claim.UpdatedAt.Should().BeCloseTo(await fixture.ReadStoreUtcNowAsync(ct), TimeSpan.FromSeconds(15));
            claim.RetryCount.Should().Be(existing ? 3 : 0);
            claim.Function.Should().Be(existing ? "snapshot.original" : "snapshot.updated");
            claim.ContractVersion.Should().Be(existing ? "1" : "2");
            claim.Request.Should().Equal(existing ? [1, 2, 3] : [4, 5, 6]);
            claim.CorrelationId.Should().Be(existing ? "original-root" : "updated-root");
            claim.CausationId.Should().Be(existing ? "original-cause" : "updated-cause");
            claim.TenantId.Should().BeNull();
            claim.CronJob.Function.Should().Be("snapshot.updated");
        }
    }

    [Fact]
    public virtual async Task concurrent_cron_batches_with_opposite_order_are_deduplicated()
    {
        var ct = AbortToken;
        await using var firstHost = await fixture.StartHostAsync("batch-order-a", ct);
        await using var secondHost = await fixture.StartPeerHostAsync("batch-order-b", ct);
        var definitions = Enumerable
            .Range(0, 8)
            .Select(_ => new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "batch.order",
                Expression = "* * * * *",
            })
            .ToArray();
        await firstHost.Persistence.InsertCronJobsAsync(definitions, ct);
        var dispatches = definitions
            .OrderBy(x => x.Id)
            .Select(x => new JobManagerDispatchContext(x.Id)
            {
                FunctionName = x.Function,
                Expression = x.Expression,
                ScheduleRevision = x.ScheduleRevision,
            })
            .ToArray();
        var claims = await Task.WhenAll(
            firstHost
                .Persistence.QueueCronJobOccurrencesAsync((_ScheduledAt, dispatches), ct)
                .ToArrayAsync(ct)
                .AsTask(),
            secondHost
                .Persistence.QueueCronJobOccurrencesAsync(
                    (_ScheduledAt, [.. dispatches.OrderByDescending(x => x.Id)]),
                    ct
                )
                .ToArrayAsync(ct)
                .AsTask()
        );
        claims.SelectMany(x => x).Select(x => x.CronJobId).Should().BeEquivalentTo(definitions.Select(x => x.Id));
        await using var db = await firstHost.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);
        (await db.Set<CronJobOccurrenceEntity>().CountAsync(ct)).Should().Be(definitions.Length);
    }

    /// <summary>
    /// Records the reads issued inside a <see cref="Window" /> keyed on the test's async flow so background pollers are
    /// excluded. The per-row definition locks select a constant and are left out.
    /// </summary>
    private sealed class ClaimReadCapture : JobsCommandInterceptor
    {
        private readonly AsyncLocal<bool> _capturing = new();

        public ConcurrentQueue<string> Commands { get; } = new();

        public IDisposable Window()
        {
            Commands.Clear();
            _capturing.Value = true;

            return new CaptureWindow(this);
        }

        public override void CommandExecuting(DbCommand command)
        {
            if (
                _capturing.Value
                && SqlStatementKind.Is(command.CommandText, "SELECT")
                && !command.CommandText.TrimStart().StartsWith("SELECT 1", StringComparison.Ordinal)
            )
            {
                Commands.Enqueue(command.CommandText);
            }
        }

        private sealed class CaptureWindow(ClaimReadCapture capture) : IDisposable
        {
            public void Dispose() => capture._capturing.Value = false;
        }
    }
}

/// <summary>
/// The batch-claim facts that read the store's statements, which only a server driver publishes.
/// </summary>
public abstract class JobsServerNativeCronClaimConformanceTests<TFixture>(TFixture fixture)
    : JobsNativeCronClaimConformanceTests<TFixture>(fixture)
    where TFixture : class, IJobsCoordinationFixture
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public virtual Task cron_claim_batches_reads_and_returns_stored_state(
        int existingCount,
        bool reclaimExpiredOwner
    ) => VerifyCronClaimBatchesReadsAndReturnsStoredStateAsync(existingCount, reclaimExpiredOwner);
}
