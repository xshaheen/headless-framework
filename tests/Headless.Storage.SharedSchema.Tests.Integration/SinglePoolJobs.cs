// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.UnitOfWork;

namespace Tests;

internal sealed record SinglePoolJobArgs(int Index);

[Job(SinglePoolJob.Function, FailurePolicy = typeof(NoRetryFailurePolicy))]
internal sealed class SinglePoolJob : IJob<SinglePoolJobArgs>
{
    public const string Function = "tests.single-pool";

    public ValueTask<Result> ExecuteAsync(JobContext<SinglePoolJobArgs> context, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(Result.Success);
    }
}

internal sealed partial class SinglePoolJobsModule : IModule;

/// <summary>The jobs one attempt of a unit of work schedules: a plain one, a keyed one, and an idempotent one.</summary>
internal sealed record SinglePoolJobRun(Guid Plain, Guid Keyed, Guid Idempotent)
{
    public Guid[] Ids => [Plain, Keyed, Idempotent];
}

internal static class SinglePoolJobs
{
    // Far enough ahead that no scheduler could ever find the run due.
    private static readonly DateTimeOffset _DueAt = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Schedules the three jobs inside <paramref name="unit" />, repeating the keyed and the idempotent call so the
    /// duplicate paths run inside the same transaction as the writes that follow them.
    /// </summary>
    public static async Task<SinglePoolJobRun> ScheduleAsync(
        IUnitOfWork unit,
        int index,
        CancellationToken cancellationToken
    )
    {
        var args = new SinglePoolJobArgs(index);
        var plain = await unit.Jobs.ScheduleAsync(args, _DueAt, cancellationToken);

        var key = _Key(index);
        var keyed = await unit.Jobs.ScheduleKeyedAsync(key, args, _DueAt, cancellationToken);
        keyed
            .Disposition.Should()
            .Be(JobScheduleDisposition.Created, "a rolled-back attempt must not leave its business key behind");

        var repeatedKey = await unit.Jobs.ScheduleKeyedAsync(key, args, _DueAt, cancellationToken);
        repeatedKey.Disposition.Should().Be(JobScheduleDisposition.Existing);
        repeatedKey.RunId.Should().Be(keyed.RunId);

        var options = new JobOptions
        {
            IdempotencyKey = string.Create(CultureInfo.InvariantCulture, $"single-pool-{index}"),
            IdempotencyTtl = TimeSpan.FromHours(1),
        };
        var idempotent = await unit.Jobs.EnqueueAsync(args, options, cancellationToken);
        var repeatedIdempotent = await unit.Jobs.EnqueueAsync(args, options, cancellationToken);
        repeatedIdempotent.Should().Be(idempotent);

        return new SinglePoolJobRun(plain, keyed.RunId!.Value, idempotent);
    }

    /// <summary>
    /// Asserts that the store holds exactly the jobs of the committed attempts: <paramref name="committed" /> is indexed
    /// by unit, and <paramref name="scheduled" /> holds the identifiers every attempt was given.
    /// </summary>
    public static async Task AssertOnlyCommittedAsync(
        IJobInspector inspector,
        IReadOnlyList<SinglePoolJobRun> committed,
        IReadOnlyCollection<Guid> scheduled,
        CancellationToken cancellationToken
    )
    {
        var committedIds = committed.SelectMany(static run => run.Ids).ToArray();
        var rolledBackIds = scheduled.Except(committedIds).ToArray();

        rolledBackIds
            .Should()
            .HaveCountGreaterThanOrEqualTo(committedIds.Length, "every unit rolled back at least one attempt");

        foreach (var id in committedIds)
        {
            (await inspector.GetRunAsync(id, cancellationToken)).Should().NotBeNull();
        }

        foreach (var id in rolledBackIds)
        {
            (await inspector.GetRunAsync(id, cancellationToken)).Should().BeNull();
        }

        (await inspector.GetLiveJobIdsAsync([.. scheduled], cancellationToken)).Should().BeEquivalentTo(committedIds);
        (await inspector.CountRunsAsync(new JobRunQuery(), cancellationToken: cancellationToken))
            .Count.Should()
            .Be(committedIds.Length, "no attempt may leave a run the callers never saw");

        for (var index = 0; index < committed.Count; index++)
        {
            var snapshot = await inspector.FindByBusinessKeyAsync(
                new JobKeyScope(SinglePoolJob.Function),
                _Key(index),
                cancellationToken
            );

            snapshot.Should().NotBeNull();
            snapshot.RunId.Should().Be(committed[index].Keyed);
        }
    }

    private static JobKey _Key(int index)
    {
        return new JobKey(string.Create(CultureInfo.InvariantCulture, $"single-pool-{index}"));
    }
}
