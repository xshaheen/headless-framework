// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Coordination;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Reliability;
using Headless.Sql.PostgreSql;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

public sealed partial class OutboxBridgeIntegrationTests
{
    [Fact]
    public async Task should_not_treat_a_durable_messaging_delay_as_atomic_jobs_enlistment()
    {
        // The store picks the row's status by comparing its expiry with the database clock, so the app clock is
        // frozen at the database's own instant rather than at an arbitrary one.
        var publishedAt = await _ReadDatabaseNowAsync();
        await using var provider = await _BuildProviderAsync(
            services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(publishedAt)),
            includeJobs: true
        );
        await _CreateJobsSchemaAsync(provider);
        await using var scope = provider.CreateAsyncScope();
        var marker = $"delayed-deadline-{Guid.NewGuid():N}";
        var delay = TimeSpan.FromHours(1);
        await scope
            .ServiceProvider.GetRequiredService<IBus>()
            .PublishAsync(
                // The test needs a stored message outside any unit, which IBus sends only under a signal topic.
                SignalTopic.FromRuntimeName<OrderShipped>(OrderShipped.Topic.Name),
                new OrderShipped(marker),
                new PublishOptions
                {
                    DeliveryMode = DeliveryMode.Durable,
                    Delay = delay,
                    MessageId = marker,
                },
                AbortToken
            );
        var published = (await _ReadPublishedAsync(provider, marker)).Should().ContainSingle().Subject;
        published.Message.Headers[Headers.DelayTime].Should().Be(delay.ToString());

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(AbortToken);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """SELECT "status_name", "expires_at" FROM headless."messaging_published" WHERE "message_id" = @id""";
            command.Parameters.AddWithValue("id", marker);
            await using var reader = await command.ExecuteReaderAsync(AbortToken);
            (await reader.ReadAsync(AbortToken)).Should().BeTrue();
            reader.GetString(0).Should().Be("Delayed");
            (await reader.GetFieldValueAsync<DateTimeOffset>(1, AbortToken)).Should().Be(publishedAt + delay);
        }

        // A durable delay is a Messaging row the relay releases later, never a Jobs row.
        (await _ReadDeadlineRowsAsync(provider, marker)).Should().BeEmpty();
        (await _ReadPublishedAsync(provider, marker)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_compose_consumed_facts_outbox_and_atomic_keyed_deadline(bool retryProducer)
    {
        var fault = new OutboxFault { FailuresRemaining = retryProducer ? 1 : 0 };
        await using var provider = await _BuildProviderAsync(
            services => _AddFaultingDispatcher(services, fault),
            options => options.ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>(),
            includeJobs: true
        );
        await _CreateJobsSchemaAsync(provider);
        var evidence = provider.GetRequiredService<EmissionEvidence>();
        var deadline = provider.GetRequiredService<DeadlineEvidence>();
        var incomingId = Guid.NewGuid().ToString("N");
        var incoming = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = incomingId,
                [Headers.MessageName] = "orders.ship",
                [Headers.ContractVersion] = "2",
                [Headers.CorrelationId] = "composition-root",
                [Headers.TenantId] = "composition-tenant",
            },
            new ShipOrder("composition")
        );

        using var incomingTrace = new Activity("composition-incoming");
        incomingTrace.Start();

        if (retryProducer)
        {
            // The consumer's save ran its domain handler before the outbox fault, so the save does not replay: the
            // fault surfaces to the consumer pipeline, which redelivers, and nothing from the attempt committed.
            var faulted = async () =>
                await _InvokeStoredConsumerAsync<ShipOrder, ShipOrderConsumer>(provider, incoming);
            (await faulted.Should().ThrowAsync<Exception>())
                .Which.ToString()
                .Should()
                .Contain(nameof(TransientOutboxException));
            evidence.LocalHandlerCalls.Should().Be(1);
            fault.Attempts.Should().ContainSingle();
            (await _ReadPublishedAsync(provider, "evt-derived")).Should().BeEmpty();
            (await _CountOrdersAsync()).Should().Be(0);

            return;
        }

        await _InvokeStoredConsumerAsync<ShipOrder, ShipOrderConsumer>(provider, incoming);
        evidence.Parent.Should().NotBeNull();
        evidence.Parent.CausationId.Should().Be(incomingId);
        evidence.Parent.CorrelationId.Should().Be("composition-root");
        evidence.LocalHandlerCalls.Should().Be(1);
        evidence.Children.Should().HaveCount(2);
        fault.Attempts.Should().ContainSingle();

        var published = await _ReadPublishedAsync(provider, "evt-derived");
        published.Should().HaveCount(2);
        foreach (var occurrence in evidence.Children)
        {
            _AssertOccurrence(
                published.Single(row => string.Equals(row.Id, occurrence.EventId, StringComparison.Ordinal)),
                occurrence
            );
            occurrence.CausationId.Should().Be(evidence.Parent.EventId);
        }

        // The second consumer receives the exact deserialized durable outbox envelope. Broker delivery is covered
        // by transport conformance; this test owns application, occurrence, consumer, and deadline composition.
        var stored = published.Single(row =>
            string.Equals(row.Message.Headers[Headers.MessageName], "orders.shipped", StringComparison.Ordinal)
        );

        deadline.FailAfterWrite = true;

        var failedDelivery = async () =>
            await _InvokeStoredConsumerAsync<OrderShipped, DeadlineConsumer>(provider, stored.Message);

        var failure = await failedDelivery.Should().ThrowAsync<Exception>();
        failure.Which.ToString().Should().Contain(nameof(DeadlineWriteFailureException));
        (await _ReadDeadlineRowsAsync(provider, stored.Id)).Should().BeEmpty();
        (await _CountDeadlineReceiptsAsync(provider, stored.Id)).Should().Be(0);
        (await _CountOrdersAsync()).Should().Be(1);
        (await _ReadPublishedAsync(provider, "evt-derived")).Should().HaveCount(2);

        deadline.FailAfterWrite = false;
        using var retryTrace = new Activity("composition-redelivery");
        retryTrace.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom()).Start();
        await _InvokeStoredConsumerAsync<OrderShipped, DeadlineConsumer>(provider, stored.Message);
        var committed = (await _ReadDeadlineRowsAsync(provider, stored.Id)).Should().ContainSingle().Subject;
        committed.Generation.Should().Be(1);
        committed.IsCurrentGeneration.Should().BeTrue();
        committed.ContractVersion.Should().Be("4");
        committed.CorrelationId.Should().Be("composition-root");
        committed.CausationId.Should().Be(stored.Id);
        committed.TenantId.Should().Be("composition-tenant");
        committed.CausationId.Should().NotBe(retryTrace.TraceId.ToString());
        (await _CountDeadlineReceiptsAsync(provider, stored.Id)).Should().Be(1);

        await _InvokeStoredConsumerAsync<OrderShipped, DeadlineConsumer>(provider, stored.Message);
        var observed = (await _ReadDeadlineRowsAsync(provider, stored.Id)).Should().ContainSingle().Subject;
        observed.Id.Should().Be(committed.Id);
        observed.Generation.Should().Be(1);
        (await _CountDeadlineReceiptsAsync(provider, stored.Id)).Should().Be(1);
        deadline
            .Results.Select(result => result.Disposition)
            .Should()
            .Equal(JobScheduleDisposition.Created, JobScheduleDisposition.Created, JobScheduleDisposition.Existing);
        deadline.Results.Should().OnlyContain(result => result.IsProvisional);
    }

    private void _RegisterJobs(IServiceCollection services)
    {
        services.AddHeadlessCoordination(setup => setup.UsePostgreSql(fixture.ConnectionString));
        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices();
            options.AddModule<DeadlineModule>();
            options.UseEntityFramework(ef =>
                ef.UsePortableClaims(PostgreSqlDialect.Instance)
                    .UseJobsDbContext<JobsDbContext>(db => db.UseNpgsql(fixture.ConnectionString))
            );
        });
        services.AddSingleton<DeadlineEvidence>();
    }

    private async Task _CreateJobsSchemaAsync(IServiceProvider provider)
    {
        await using var context = await provider
            .GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        try
        {
            await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);
        }
        catch (PostgresException exception)
            when (string.Equals(exception.SqlState, PostgresErrorCodes.DuplicateTable, StringComparison.Ordinal))
        {
            // Another theory case already created this collection's Jobs schema.
        }
    }

    private async Task<DateTimeOffset> _ReadDatabaseNowAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT clock_timestamp()";
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();

        return await reader.GetFieldValueAsync<DateTimeOffset>(0, AbortToken);
    }

    private async Task<TimeJobEntity[]> _ReadDeadlineRowsAsync(IServiceProvider provider, string key)
    {
        await using var context = await provider
            .GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        return await context
            .Set<TimeJobEntity>()
            .AsNoTracking()
            .Where(row => row.BusinessKey == key)
            .ToArrayAsync(AbortToken);
    }

    private async Task<int> _CountDeadlineReceiptsAsync(IServiceProvider provider, string id)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<BridgeTestDbContext>()
            .DeadlineReceipts.CountAsync(row => row.Id == id, AbortToken);
    }

    private async Task _InvokeStoredConsumerAsync<TMessage, TConsumer>(IServiceProvider provider, Message message)
        where TMessage : class
        where TConsumer : IConsume<TMessage>
    {
        var descriptor = _GetDescriptor<TConsumer>(provider);
        var medium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = message,
            Lane = MessageLane.Bus,
            Content = provider.GetRequiredService<IMessageSerializer>().Serialize(message),
        };
        await provider
            .GetRequiredService<ISubscribeInvoker>()
            .InvokeAsync(new ConsumerContext(descriptor, medium), AbortToken);
    }

    internal sealed class DeadlineReceipt
    {
        public required string Id { get; init; }
    }

    internal sealed class DeadlineEvidence
    {
        public bool FailAfterWrite { get; set; }
        public DateTimeOffset Due { get; } = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        public List<JobScheduleResult> Results { get; } = [];
    }

    private sealed class DeadlineWriteFailureException : Exception;

    [BusConsumer("tests.bridge.deadline")]
    internal sealed class DeadlineConsumer(
        BridgeTestDbContext db,
        IUnitOfWorkFactory unitOfWorkFactory,
        DeadlineEvidence evidence
    ) : IConsume<OrderShipped>
    {
        public async ValueTask ConsumeAsync(ConsumeContext<OrderShipped> context, CancellationToken cancellationToken)
        {
            await unitOfWorkFactory.RunAsync(
                db,
                async (unitOfWork, token) =>
                {
                    if (!await db.DeadlineReceipts.AnyAsync(row => row.Id == context.MessageId, token))
                    {
                        db.DeadlineReceipts.Add(new DeadlineReceipt { Id = context.MessageId });
                        await db.SaveChangesAsync(token);
                    }

                    evidence.Results.Add(
                        await unitOfWork.Jobs.ScheduleKeyedAsync<DeadlineJob>(
                            new JobKey(context.MessageId),
                            evidence.Due,
                            new JobOptions
                            {
                                CorrelationId = context.CorrelationId,
                                CausationId = context.MessageId,
                                TenantId = context.TenantId,
                            },
                            token
                        )
                    );
                    if (evidence.FailAfterWrite)
                    {
                        throw new DeadlineWriteFailureException();
                    }
                },
                cancellationToken: cancellationToken
            );
        }
    }

    private sealed class DeadlineJob : Headless.Jobs.IJob
    {
        public ValueTask ExecuteAsync(Headless.Jobs.JobContext context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private static class DeadlineRegistration
    {
        public static readonly JobFunctionDescriptor Descriptor = new(
            "composition.deadline",
            null,
            string.Empty,
            JobPriority.Normal,
            1,
            "4"
        );
    }

    private sealed class DeadlineModule : IJobsModule
    {
        private DeadlineModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [DeadlineRegistration.Descriptor.FunctionName] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 1,
                        Delegate = static (_, _, _) => Task.CompletedTask,
                        JobType = typeof(DeadlineJob),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [DeadlineRegistration.Descriptor.FunctionName] = DeadlineRegistration.Descriptor,
                }
            );
        }
    }
}
