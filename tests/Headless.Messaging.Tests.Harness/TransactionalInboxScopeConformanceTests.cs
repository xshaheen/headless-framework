// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.EntityFramework;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Guarantees;
using Tests.Helpers;

namespace Tests;

/// <summary>Exercises the real consume executor and EF inbox transaction with each relational provider.</summary>
public abstract class TransactionalInboxScopeConformanceTests : TestBase
{
    protected abstract void ConfigureContext(DbContextOptionsBuilder options);

    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    protected abstract string CreateEffectsTableSql { get; }

    protected abstract string ReplaceAttemptSql(string receivedTable);

    [Theory]
    [InlineData(false, false, true, null, false, MessageLane.Bus)]
    [InlineData(true, false, true, null, false, MessageLane.Bus)]
    [InlineData(false, true, true, null, false, MessageLane.Bus)]
    [InlineData(true, true, true, null, false, MessageLane.Bus)]
    [InlineData(false, false, true, "dispatch-tenant", false, MessageLane.Bus)]
    [InlineData(false, true, true, "dispatch-tenant", false, MessageLane.Bus)]
    [InlineData(false, false, false, "dispatch-tenant", false, MessageLane.Bus)]
    [InlineData(true, false, true, null, true, MessageLane.Bus)]
    [InlineData(false, true, true, null, true, MessageLane.Bus)]
    [InlineData(false, false, true, "dispatch-tenant", true, MessageLane.Bus)]
    [InlineData(true, true, true, "dispatch-tenant", true, MessageLane.Bus)]
    [InlineData(false, false, true, "dispatch-tenant", false, MessageLane.Queue)]
    [InlineData(true, true, true, null, false, MessageLane.Queue)]
    [InlineData(false, false, false, "dispatch-tenant", false, MessageLane.Queue)]
    [InlineData(false, false, true, "dispatch-tenant", true, MessageLane.Queue)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_or_rollback_handler_state_and_outbox_in_the_attempt_scope(
        bool explicitSave,
        bool rejectFence,
        bool propagateTenant,
        string? ambientTenant,
        bool pooled,
        MessageLane lane
    )
    {
        var state = new ExecutionState { ExplicitSave = explicitSave };
        await using var provider = _CreateProvider(state, propagateTenant, pooled, lane);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        using var callerTenantScope = currentTenant.Change(ambientTenant);
        var storage = provider.GetRequiredService<IDataStorage>();
        var tableNames = provider.GetRequiredService<IStorageTableNames>();
        await _CreateTablesAsync(provider);

        var descriptor = _GetDescriptor(provider);
        ValueTask<InboxAdmissionResult> admit() => _AdmitAsync(storage, descriptor, state, lane, "envelope-tenant");

        var admitted = await admit();
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        if (rejectFence)
        {
            state.BeforeHandlerReturns = async cancellationToken =>
            {
                // A separate committed connection replaces the persisted fence after application work.
                // Completing with the original attempt must now fail the real provider's CAS.
                await using var competingScope = provider.CreateAsyncScope();
                var db = competingScope.ServiceProvider.GetRequiredService<InboxScopeDbContext>();
                await db.Database.OpenConnectionAsync(cancellationToken);
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = ReplaceAttemptSql(tableNames.GetReceivedTableName());
                var id = command.CreateParameter();
                id.ParameterName = "@id";
                id.Value = admitted.Message.StorageId;
                command.Parameters.Add(id);
                var attempt = command.CreateParameter();
                attempt.ParameterName = "@attempt";
                attempt.Value = Guid.NewGuid();
                command.Parameters.Add(attempt);
                (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
            };
        }

        await using var dispatchScope = provider.CreateAsyncScope();
        var result = await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        result.Succeeded.Should().Be(!rejectFence, "{0}", result.Exception);
        currentTenant
            .Id.Should()
            .Be(ambientTenant, "the attempt must restore the caller's tenant on success or failure");
        if (rejectFence)
        {
            result.Exception.Should().BeOfType<StaleInboxAttemptException>();
        }

        state.HandlerEntries.Should().Be(1);
        state.HandlerContext.Should().BeSameAs(state.MiddlewareContext);
        state.HandlerHadTransaction.Should().BeTrue("the configured context must own the runner's transaction");
        state.MiddlewareHadTransaction.Should().BeTrue();
        state.ContextDisposedBeforeHandlerReturned.Should().BeFalse();
        state
            .HandlerContext!.DisposeCount.Should()
            .BeGreaterThan(state.DisposeCountAtHandlerEntry, "the attempt scope must end after commit or rollback");
        var expectedTenant = propagateTenant ? "envelope-tenant" : ambientTenant;
        if (!pooled)
        {
            // A pooled instance is constructed once, not per resolution, so only a per-scope context proves the
            // attempt's tenant is in place before the scope resolves it.
            state.HandlerContext.TenantAtResolution.Should().Be(expectedTenant);
        }

        state.HandlerTenant.Should().Be(expectedTenant);
        state.TenantsAtSave.Should().NotBeEmpty().And.AllBe(expectedTenant);

        await using var verificationScope = provider.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<InboxScopeDbContext>();
        var effect = await verificationDb
            .Effects.IgnoreQueryFilters()
            .SingleOrDefaultAsync(e => e.Id == state.Id, AbortToken);
        if (rejectFence)
        {
            effect.Should().BeNull();
        }
        else
        {
            effect.Should().NotBeNull();
            effect!.TenantId.Should().Be(expectedTenant);
        }

        var monitoring = storage.GetMonitoringApi();
        foreach (var outgoingLane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var outgoing = await monitoring.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "tests.inbox-scope.output",
                    Content = state.Id.ToString(),
                    Lane = outgoingLane,
                    PageSize = 10,
                },
                AbortToken
            );
            outgoing.Items.Should().HaveCount(rejectFence ? 0 : 1);
        }

        if (!rejectFence)
        {
            (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.SucceededDuplicate);
        }
        else
        {
            (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        }
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_refuse_a_tenant_owned_write_when_a_message_without_a_tenant_runs_under_an_ambient_one(
        MessageLane lane
    )
    {
        var state = new ExecutionState();
        await using var provider = _CreateProvider(state, propagateTenant: true, pooled: false, lane);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        using var callerTenantScope = currentTenant.Change("dispatch-tenant");
        await _CreateTablesAsync(provider);
        var descriptor = _GetDescriptor(provider);
        var storage = provider.GetRequiredService<IDataStorage>();
        var admitted = await _AdmitAsync(storage, descriptor, state, lane, tenantId: null);

        await using var dispatchScope = provider.CreateAsyncScope();
        var result = await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        // The write guard refuses the row. Borrowing the dispatcher's tenant would store it under a tenant the message
        // never named.
        result.Succeeded.Should().BeFalse();
        result.Exception!.InnerException.Should().BeOfType<MissingTenantContextException>();
        state.HandlerEntries.Should().BePositive();
        state.HandlerTenant.Should().BeNull();
        currentTenant.Id.Should().Be("dispatch-tenant", "the attempt must restore the caller's tenant");

        await using var verificationScope = provider.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<InboxScopeDbContext>();
        var stored = await verificationDb
            .Effects.IgnoreQueryFilters()
            .AnyAsync(effect => effect.Id == state.Id, AbortToken);
        stored.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, MessageLane.Bus)]
    [InlineData(true, MessageLane.Bus)]
    [InlineData(false, MessageLane.Queue)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_give_the_rehearsal_a_scope_of_its_own_and_commit_the_handlers_writes_once(
        bool pooled,
        MessageLane lane
    )
    {
        // given
        var state = new ExecutionState();
        await using var provider = _CreateProvider(state, propagateTenant: true, pooled, lane, rehearses: true);
        await _CreateTablesAsync(provider);
        var descriptor = _GetDescriptor(provider);
        var storage = provider.GetRequiredService<IDataStorage>();
        var admitted = await _AdmitAsync(storage, descriptor, state, lane, "envelope-tenant");

        // when
        await using var dispatchScope = provider.CreateAsyncScope();
        var result = await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(admitted.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);

        // then: each pass resolved its own services and started on a context that tracked nothing
        result.Succeeded.Should().BeTrue("{0}", result.Exception);
        state.HandlerEntries.Should().Be(2);
        state.HandlerScopes.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        state.TrackedAtHandlerEntry.Should().Equal(0, 0);
        state.TenantsAtSave.Should().NotBeEmpty().And.AllBe("envelope-tenant");

        // then: the handler left its write to the flush, so the rehearsal flushed it too, and only one pass committed
        await using var verificationScope = provider.CreateAsyncScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<InboxScopeDbContext>();
        (await verificationDb.Effects.IgnoreQueryFilters().CountAsync(e => e.Id == state.Id, AbortToken))
            .Should()
            .Be(1);
        var outgoing = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "tests.inbox-scope.output",
                    Content = state.Id.ToString(),
                    Lane = MessageLane.Bus,
                    PageSize = 10,
                },
                AbortToken
            );
        outgoing.Items.Should().ContainSingle();
    }

    private ServiceProvider _CreateProvider(
        ExecutionState state,
        bool propagateTenant,
        bool pooled,
        MessageLane lane,
        bool rehearses = false
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton(state);
        services.AddScoped<AttemptScope>();

        // The test projects turn the rehearsal off for the whole process, so every host here says which it wants.
        services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = rehearses);

        if (pooled)
        {
            services.AddHeadlessDbContextPool<InboxScopeDbContext>(ConfigureContext);
        }
        else
        {
            services.AddHeadlessDbContext<InboxScopeDbContext>(ConfigureContext);
        }

        builder.AddHeadlessTenancy(tenancy => tenancy.EntityFramework(ef => ef.GuardTenantWrites()));
        if (propagateTenant)
        {
            builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.PropagateTenant()));
        }

        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorage(setup);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.Transactional;
        });
        messagingBuilder.AddBusConsumeMiddleware<InboxScopeMiddleware>();
        messagingBuilder.AddQueueConsumeMiddleware<InboxScopeMiddleware>();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(InboxScopeMessage.Topic, MessageLanes.Both);
            messaging.Message(InboxScopeOutput.Topic, MessageLanes.Both);
            if (lane is MessageLane.Queue)
            {
                messaging.AddModule<InboxScopeQueueModule>();
            }
            else
            {
                messaging.AddModule<InboxScopeModule>();
            }
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task _CreateTablesAsync(ServiceProvider provider)
    {
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        await using var setupScope = provider.CreateAsyncScope();
        var db = setupScope.ServiceProvider.GetRequiredService<InboxScopeDbContext>();
        await db.Database.ExecuteSqlRawAsync(CreateEffectsTableSql, AbortToken);
    }

    private static ConsumerExecutorDescriptor _GetDescriptor(ServiceProvider provider)
    {
        return provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(descriptors => descriptors)
            .Single();
    }

    private static ValueTask<InboxAdmissionResult> _AdmitAsync(
        IDataStorage storage,
        ConsumerExecutorDescriptor descriptor,
        ExecutionState state,
        MessageLane lane,
        string? tenantId
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = state.Id.ToString(),
                [Headers.MessageName] = descriptor.MessageName,
                [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
                [Headers.TenantId] = tenantId,
            },
            new InboxScopeMessage(state.Id)
        );

        return storage.AdmitReceivedMessageAsync(
            descriptor.MessageName,
            descriptor.ConsumerIdentity!,
            descriptor.MessageContractVersion!,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = lane,
            },
            cancellationToken: AbortToken
        );
    }

    public sealed record InboxScopeMessage(Guid Id)
    {
        public static readonly SignalTopic<InboxScopeMessage> Topic = new("tests.inbox-scope");
    }

    public sealed record InboxScopeOutput(Guid Id)
    {
        public static readonly CommittedTopic<InboxScopeOutput> Topic = new("tests.inbox-scope.output");
    }

    public sealed class InboxScopeEffect : IMultiTenant
    {
        public Guid Id { get; set; }

        public string? TenantId { get; set; }
    }

    // Pool-safe: it keeps per-attempt observations in the singleton ExecutionState and counts disposals instead of
    // flagging them, because a pooled instance serves several scopes in one test.
    public sealed class InboxScopeDbContext(
        DbContextOptions<InboxScopeDbContext> options,
        ICurrentTenant currentTenant,
        ExecutionState state
    ) : HeadlessDbContext(options)
    {
        public DbSet<InboxScopeEffect> Effects => Set<InboxScopeEffect>();

        public override string? DefaultSchema => null;

        public string? TenantAtResolution { get; } = currentTenant.Id;

        public int DisposeCount { get; private set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<InboxScopeEffect>().ToTable("TenantInboxScopeEffects").HasKey(effect => effect.Id);
            base.OnModelCreating(modelBuilder);
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            state.TenantsAtSave.Add(TenantId);
            return base.SaveChangesAsync(cancellationToken);
        }

        public override async ValueTask DisposeAsync()
        {
            DisposeCount++;
            await base.DisposeAsync();
        }
    }

    public sealed class ExecutionState
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool ExplicitSave { get; init; }
        public string? HandlerTenant { get; set; }
        public InboxScopeDbContext? HandlerContext { get; set; }
        public InboxScopeDbContext? MiddlewareContext { get; set; }
        public bool HandlerHadTransaction { get; set; }
        public bool MiddlewareHadTransaction { get; set; }
        public bool ContextDisposedBeforeHandlerReturned { get; set; }
        public int DisposeCountAtHandlerEntry { get; set; }
        public List<string?> TenantsAtSave { get; } = [];
        public int HandlerEntries { get; set; }
        public List<AttemptScope> HandlerScopes { get; } = [];
        public List<int> TrackedAtHandlerEntry { get; } = [];
        public Func<CancellationToken, Task>? BeforeHandlerReturns { get; set; }
    }

    public sealed class InboxScopeMiddleware(InboxScopeDbContext db, ExecutionState state)
        : IConsumeMiddleware<ConsumeContext>
    {
        public async ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        )
        {
            state.MiddlewareContext = db;
            state.MiddlewareHadTransaction = db.Database.CurrentTransaction is not null;
            var disposeCount = db.DisposeCount;
            var outcome = await next(cancellationToken);
            state.ContextDisposedBeforeHandlerReturned = db.DisposeCount != disposeCount;

            return outcome;
        }
    }

    public sealed class InboxScopeModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(InboxScopeMessage.Topic);

            catalog.AddBusConsumer<InboxScopeConsumer, InboxScopeMessage>(
                "tests.inbox-scope.consumer",
                everyInstance: false,
                TestConsumerDispatch.FromServices<InboxScopeConsumer, InboxScopeMessage>()
            );
        }
    }

    /// <summary>The same consumer declared on the Queue lane, so the theory proves the attempt scope on both lanes.</summary>
    public sealed class InboxScopeQueueModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(InboxScopeMessage.Topic);

            catalog.AddQueueConsumer<InboxScopeConsumer, InboxScopeMessage>(
                "tests.inbox-scope.queue-consumer",
                TestConsumerDispatch.FromServices<InboxScopeConsumer, InboxScopeMessage>()
            );
        }
    }

    /// <summary>A scoped service, so its instance identifies the scope the consumer was resolved from.</summary>
    public sealed class AttemptScope;

    public sealed class InboxScopeConsumer(InboxScopeDbContext db, AttemptScope scope, ExecutionState state)
        : IConsume<InboxScopeMessage>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<InboxScopeMessage> context,
            CancellationToken cancellationToken
        )
        {
            state.HandlerEntries++;
            state.HandlerScopes.Add(scope);
            state.TrackedAtHandlerEntry.Add(db.ChangeTracker.Entries().Count());
            state.HandlerContext = db;
            state.DisposeCountAtHandlerEntry = db.DisposeCount;
            state.HandlerTenant = db.TenantId;
            state.HandlerHadTransaction = db.Database.CurrentTransaction is not null;
            await db.Effects.AddAsync(new InboxScopeEffect { Id = context.Message.Id }, cancellationToken);
            if (state.ExplicitSave)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            // The runner enlisted this attempt in a unit and handed it over on the context; publishing through
            // it is what makes the rows share the attempt's fate. An injected IBus/IQueue would write standalone
            // rows that survive the fence rejection this test forces.
            var unitOfWork = context.UnitOfWork
                ?? throw new InvalidOperationException(
                    "The transactional inbox guarantee must hand the consumer its unit."
                );
            var output = new InboxScopeOutput(context.Message.Id);
            await unitOfWork.Outbox.PublishAsync(InboxScopeOutput.Topic, output, cancellationToken);
            await unitOfWork.Outbox.EnqueueAsync(InboxScopeOutput.Topic, output, cancellationToken);
            if (state.BeforeHandlerReturns is { } beforeHandlerReturns)
            {
                await beforeHandlerReturns(cancellationToken);
            }

            return Result.Success;
        }
    }
}
