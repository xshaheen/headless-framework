// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

public sealed partial class OutboxBridgeIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_require_fresh_unit_of_work_after_coordinated_local_write_fails(
        bool synchronous,
        bool failDuringDrain
    )
    {
        var fault = new OutboxFault { FailuresRemaining = failDuringDrain ? 0 : 1 };
        var evidence = new CoordinatedRetryEvidence { FailDuringDrain = failDuringDrain };
        await using var provider = await _BuildProviderAsync(
            services =>
            {
                services.RemoveAll<IDomainEventHandler<OrderShipping>>();
                services.AddSingleton(evidence);
                services.AddDomainEventHandler<OrderShipping, ScheduleLocalDeadline>();
                _AddFaultingDispatcher(services, fault);
            },
            options => options.ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>(),
            includeJobs: true
        );
        await _CreateJobsSchemaAsync(provider);

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var order = new OrderEntity { Name = evidence.Key };
            order.EmitShipping();
            if (failDuringDrain)
            {
                order.EmitShipping();
            }

            db.Orders.Add(order);

            var save = async () => await _SaveAsync(db, synchronous);
            await save.Should().ThrowAsync<TransientOutboxException>();
        }

        evidence.Calls.Should().Be(failDuringDrain ? 2 : 1);
        evidence.Writes.Should().Be(1);
        fault.Attempts.Should().HaveCount(failDuringDrain ? 0 : 1);
        (await _ReadDeadlineRowsAsync(provider, evidence.Key)).Should().BeEmpty();
        (await _CountOrdersAsync()).Should().Be(0);
        (await _CountPublishedContainingAsync(evidence.Key)).Should().Be(0);

        // Recovery reconstructs both context and graph; it cannot reuse the rolled-back handler's checkpoint.
        evidence.Calls = 0;
        evidence.FailDuringDrain = false;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var order = new OrderEntity { Name = evidence.Key };
            order.EmitShipping();
            db.Orders.Add(order);
            await _SaveAsync(db, synchronous);
        }

        evidence.Writes.Should().Be(2);
        (await _ReadDeadlineRowsAsync(provider, evidence.Key)).Should().ContainSingle();
        (await _CountOrdersAsync()).Should().Be(1);
        (await _CountPublishedContainingAsync(evidence.Key)).Should().Be(1);
    }

    private sealed class CoordinatedRetryEvidence
    {
        public string Key { get; } = $"local-deadline-{Guid.NewGuid():N}";

        // Far enough ahead that the deadline is never due, whatever the database clock reads.
        public DateTimeOffset Due { get; } = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public bool FailDuringDrain { get; set; }
        public int Calls { get; set; }
        public int Writes { get; set; }
    }

#pragma warning disable HA015 // Registered by hand: the module would add it to the hosts of the other tests.
    private sealed class ScheduleLocalDeadline(BridgeTestDbContext db, CoordinatedRetryEvidence evidence)
        : IDomainEventHandler<OrderShipping>
#pragma warning restore HA015
    {
        public async ValueTask HandleAsync(
            EventContext<OrderShipping> context,
            CancellationToken cancellationToken = default
        )
        {
            evidence.Calls++;
            if (evidence.FailDuringDrain && evidence.Calls == 2)
            {
                throw new TransientOutboxException();
            }

            if (evidence.Calls != 1)
            {
                return;
            }

            // The save pipeline bound its unit to the context; that unit's receiver is the enlisted one.
            var unitOfWork = db.UnitOfWork()
                ?? throw new InvalidOperationException("The save pipeline must have bound a unit to the context.");
            await unitOfWork.Jobs.ScheduleKeyedAsync<DeadlineJob>(
                new JobKey(evidence.Key),
                evidence.Due,
                cancellationToken
            );
            evidence.Writes++;
            context.Payload.Order.EmitIntegrationEvent(new OrderShipped(evidence.Key));
        }
    }
}
