// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.EntityFrameworkCore;

namespace Headless.Workload.Benchmarks;

public sealed class WorkloadOrder
{
    public Guid Id { get; init; }

    public required string Number { get; init; }
}

public sealed class WorkloadDbContext(DbContextOptions<WorkloadDbContext> options) : DbContext(options)
{
    public DbSet<WorkloadOrder> Orders => Set<WorkloadOrder>();
}

public sealed record OrderPlaced(Guid OrderId)
{
    public static readonly CommittedTopic<OrderPlaced> Topic = new("workload.order-placed");
}

public sealed record ProcessOrder(Guid OrderId);

/// <summary>Lets the driver wait for the handler of one operation and time it end to end.</summary>
public sealed class CompletionTracker
{
    private readonly ConcurrentDictionary<Guid, (long StartedAt, TaskCompletionSource<TimeSpan> Done)> _pending = new();

    public Task<TimeSpan> Track(Guid id)
    {
        var done = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = (Stopwatch.GetTimestamp(), done);

        return done.Task;
    }

    public void Complete(Guid id)
    {
        if (_pending.TryRemove(id, out var entry))
        {
            entry.Done.TrySetResult(Stopwatch.GetElapsedTime(entry.StartedAt));
        }
    }
}

[QueueConsumer("workload.order-placed")]
public sealed class OrderPlacedConsumer(CompletionTracker tracker) : IConsume<OrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<OrderPlaced> context, CancellationToken cancellationToken)
    {
        tracker.Complete(context.Message.OrderId);

        return ValueTask.FromResult(Result.Success);
    }
}

[Job("workload.process-order", FailurePolicy = typeof(NoRetryFailurePolicy))]
public sealed class ProcessOrderJob(CompletionTracker tracker) : IJob<ProcessOrder>
{
    public ValueTask<Result> ExecuteAsync(JobContext<ProcessOrder> context, CancellationToken cancellationToken)
    {
        tracker.Complete(context.Request.OrderId);

        return ValueTask.FromResult(Result.Success);
    }
}
