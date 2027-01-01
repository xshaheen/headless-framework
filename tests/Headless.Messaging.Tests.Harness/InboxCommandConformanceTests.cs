// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.EntityFramework;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// The same consumer calls the same command over both kinds of relational storage. EF storage commits the command with
/// the inbox record. Raw-connection storage cannot, so it refuses the command instead of committing it apart.
/// </summary>
public abstract class InboxCommandConformanceTests : TestBase
{
    private const string _MessageName = "tests.inbox-command";

    /// <summary>Points the context at the provider's test database.</summary>
    protected abstract void ConfigureContext(DbContextOptionsBuilder options);

    /// <summary>Registers the raw-connection storage, with its transactional inbox on or off.</summary>
    protected abstract void ConfigureRawStorage(MessagingSetupBuilder setup, bool transactionalInbox);

    /// <summary>Registers the storage that shares <see cref="InboxCommandDbContext" />'s transaction.</summary>
    protected abstract void ConfigureEntityFrameworkStorage(MessagingSetupBuilder setup);

    /// <summary>Creates the <c>InboxCommandEffects</c> table with its <c>Id</c> key when it is missing.</summary>
    protected abstract string CreateEffectsTableSql { get; }

    [Theory]
    [InlineData(CommandShape.OpensABlock, CommandFailure.Throws)]
    [InlineData(CommandShape.OpensABlock, CommandFailure.ReturnsAPassingError)]
    [InlineData(CommandShape.OnlySaves, CommandFailure.Throws)]
    [InlineData(CommandShape.OnlySavesSynchronously, CommandFailure.Throws)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_roll_a_failed_command_back_with_the_inbox_and_commit_both_once_on_the_next_attempt(
        CommandShape shape,
        CommandFailure failure
    )
    {
        // given: the default failure policy retries at once, and the command fails only on the first attempt
        var state = new CommandState { Handler = call => _FailFirstAttemptAsync(call, shape, failure) };
        await using var provider = await _BuildProviderAsync(state, ConfigureEntityFrameworkStorage);
        var admitted = await _AdmitAsync(provider, state.Id);

        // when
        var result = await _ExecuteAsync(provider, admitted.Message);

        // then: the second insert of the same key succeeds only because the first attempt left nothing behind
        result.Succeeded.Should().BeTrue("{0}", result.Exception);
        state.Entries.Should().Be(2);
        (await _IsStoredAsync(provider, state.Id)).Should().BeTrue();

        // then: a redelivery finds the inbox record that committed with the command
        (await _AdmitAsync(provider, state.Id)).Disposition.Should().Be(InboxAdmissionDisposition.SucceededDuplicate);
    }

    [Theory]
    [InlineData(CommandShape.OpensABlock, ContextSource.Scope)]
    [InlineData(CommandShape.OpensABlock, ContextSource.PooledScope)]
    [InlineData(CommandShape.OpensABlock, ContextSource.PooledFactory)]
    [InlineData(CommandShape.OnlySaves, ContextSource.Scope)]
    [InlineData(CommandShape.OnlySaves, ContextSource.PooledScope)]
    [InlineData(CommandShape.OnlySaves, ContextSource.PooledFactory)]
    [InlineData(CommandShape.OnlySavesSynchronously, ContextSource.Scope)]
    [InlineData(CommandShape.OnlySavesSynchronously, ContextSource.PooledScope)]
    public async Task should_refuse_a_command_that_would_commit_apart_from_a_raw_inbox(
        CommandShape shape,
        ContextSource source
    )
    {
        // given: no immediate retry, so one executor call runs one attempt
        var state = new CommandState
        {
            Handler = async call =>
            {
                if (source is ContextSource.PooledFactory)
                {
                    await using var db = await call
                        .Services.GetRequiredService<IDbContextFactory<InboxCommandDbContext>>()
                        .CreateDbContextAsync(call.CancellationToken);
                    await _RunCommandAsync(call, db, shape);

                    return;
                }

                await _RunCommandAsync(call, call.Db, shape);
            },
        };
        await using var provider = await _BuildProviderAsync(
            state,
            setup =>
            {
                ConfigureRawStorage(setup, transactionalInbox: true);
                _OneDelayedRetry(setup);
            },
            pooled: source is not ContextSource.Scope
        );
        var admitted = await _AdmitAsync(provider, state.Id);

        // when
        var result = await _ExecuteAsync(provider, admitted.Message);

        // then: the refusal names both ways out, and neither the command nor the inbox record committed
        result.Succeeded.Should().BeFalse();
        var refusal = result.Exception!.GetBaseException();
        refusal.Should().BeOfType<InvalidOperationException>();
        refusal.Message.Should().Contain("UsePostgreSqlEntityFramework<TContext>()");
        refusal.Message.Should().Contain("UseSqlServerEntityFramework<TContext>()");
        refusal.Message.Should().Contain("EnableTransactionalInbox = false");
        state.Entries.Should().Be(1);
        (await _IsStoredAsync(provider, state.Id)).Should().BeFalse();
        (await _AdmitAsync(provider, state.Id)).Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
    }

    [Theory]
    [InlineData(CommandShape.OpensABlock)]
    [InlineData(CommandShape.OnlySaves)]
    [InlineData(CommandShape.OnlySavesSynchronously)]
    public async Task should_commit_a_command_apart_when_the_storage_opted_out_of_the_transactional_inbox(
        CommandShape shape
    )
    {
        // given
        IUnitOfWork? unitOfWork = null;
        var state = new CommandState
        {
            Handler = call =>
            {
                unitOfWork = call.UnitOfWork;

                return _RunCommandAsync(call, call.Db, shape);
            },
        };
        await using var provider = await _BuildProviderAsync(state, setup =>
        {
            ConfigureRawStorage(setup, transactionalInbox: false);
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
        });
        var admitted = await _AdmitAsync(provider, state.Id);

        // when
        var result = await _ExecuteAsync(provider, admitted.Message);

        // then
        result.Succeeded.Should().BeTrue("{0}", result.Exception);
        unitOfWork.Should().BeNull();
        (await _IsStoredAsync(provider, state.Id)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_save_a_context_that_runs_on_the_raw_attempts_own_transaction(bool fails)
    {
        // given: a context placed on the unit's connection and transaction shares the attempt's fate
        var state = new CommandState
        {
            Handler = async call =>
            {
                var transaction = UnitOfWorkTransactions.RequireTransaction<DbTransaction>(
                    call.UnitOfWork!,
                    "inbox command effect write"
                );
                call.Db.Database.SetDbConnection(transaction.Connection);
                await call.Db.Database.UseTransactionAsync(transaction, call.CancellationToken);
                await _RunCommandAsync(call, call.Db, CommandShape.OnlySaves);

                if (fails)
                {
                    throw new CommandFailedException();
                }
            },
        };
        await using var provider = await _BuildProviderAsync(state, setup =>
        {
            ConfigureRawStorage(setup, transactionalInbox: true);
            _OneDelayedRetry(setup);
        });
        var admitted = await _AdmitAsync(provider, state.Id);

        // when
        var result = await _ExecuteAsync(provider, admitted.Message);

        // then
        result.Succeeded.Should().Be(!fails, "{0}", result.Exception);
        (await _IsStoredAsync(provider, state.Id)).Should().Be(!fails);
    }

    [Fact]
    public async Task should_not_refuse_a_background_task_that_outlives_the_raw_attempt()
    {
        // given: the consumer starts work it does not await, and that work saves once the attempt ended
        var attemptEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? background = null;
        ServiceProvider? root = null;
        var state = new CommandState
        {
            Handler = call =>
            {
                background = saveAfterTheAttemptAsync(call.Id);

                return Task.CompletedTask;
            },
        };
        await using var provider = await _BuildProviderAsync(state, setup =>
            ConfigureRawStorage(setup, transactionalInbox: true)
        );
        root = provider;
        var admitted = await _AdmitAsync(provider, state.Id);

        // when
        var result = await _ExecuteAsync(provider, admitted.Message);
        attemptEnded.SetResult();
        await background!.Bounded();

        // then
        result.Succeeded.Should().BeTrue("{0}", result.Exception);
        (await _IsStoredAsync(provider, state.Id)).Should().BeTrue();

        async Task saveAfterTheAttemptAsync(Guid id)
        {
            await attemptEnded.Task;
            await using var scope = root!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<InboxCommandDbContext>();
            db.Effects.Add(new InboxCommandEffect { Id = id });
            await db.SaveChangesAsync(AbortToken);
        }
    }

    [Theory]
    [InlineData(DeliveryMode.Direct)]
    [InlineData(DeliveryMode.Durable)]
    public async Task should_not_follow_a_publish_into_the_consumer_that_handles_it_in_the_same_process(
        DeliveryMode deliveryMode
    )
    {
        // given: the raw attempt stays open until an every-instance consumer, which has no inbox, saved a command
        var noticeStored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var noticeId = Guid.NewGuid();
        var state = new CommandState
        {
            Handler = async call =>
            {
                try
                {
                    await call
                        .Services.GetRequiredService<IBus>()
                        .PublishAsync(
                            InboxCommandNotice.Topic,
                            new InboxCommandNotice(noticeId),
                            new PublishOptions { DeliveryMode = deliveryMode },
                            call.CancellationToken
                        );
                    await noticeStored.Task.Bounded();
                    attemptDone.SetResult();
                }
                catch (Exception exception)
                {
                    attemptDone.TrySetException(exception);

                    throw;
                }
            },
            NoticeHandler = async call =>
            {
                try
                {
                    await _RunCommandAsync(call, call.Db, CommandShape.OpensABlock);
                    noticeStored.TrySetResult();
                }
                catch (Exception exception)
                {
                    noticeStored.TrySetException(exception);

                    throw;
                }
            },
        };
        await using var provider = await _BuildProviderAsync(state, setup =>
        {
            ConfigureRawStorage(setup, transactionalInbox: true);

            // The host relays and retries, so it gets tables no other test left rows in.
            setup.ConfigureStorage(storage => storage.Schema = $"inbox_command_{Guid.NewGuid():N}");
        });
        await provider.SetupResourcesAndBootstrapAsync(AbortToken);

        // when
        await provider
            .GetRequiredService<IBus>()
            .PublishAsync(InboxCommandMessage.Topic, new InboxCommandMessage(state.Id), AbortToken);
        await attemptDone.Task.Bounded();

        // then
        (await _IsStoredAsync(provider, noticeId)).Should().BeTrue();
    }

    private static async Task _FailFirstAttemptAsync(CommandCall call, CommandShape shape, CommandFailure failure)
    {
        if (call.Entry > 1)
        {
            await _RunCommandAsync(call, call.Db, shape);

            return;
        }

        if (failure is CommandFailure.ReturnsAPassingError)
        {
            // The consumer ignores the answer, so only the mark the failed block left on the unit stops the commit.
            _ = await call.UnitOfWorkFactory.RunAsync(
                call.Db,
                async (_, ct) =>
                {
                    call.Db.Effects.Add(new InboxCommandEffect { Id = call.Id });
                    await call.Db.SaveChangesAsync(ct);

                    return (Result)Error.Unavailable();
                },
                call.CancellationToken
            );

            return;
        }

        await _RunCommandAsync(call, call.Db, shape);

        throw new CommandFailedException();
    }

    private static async Task _RunCommandAsync(CommandCall call, InboxCommandDbContext db, CommandShape shape)
    {
        if (shape is CommandShape.OpensABlock)
        {
            await call.UnitOfWorkFactory.RunAsync(
                db,
                async (_, ct) =>
                {
                    db.Effects.Add(new InboxCommandEffect { Id = call.Id });
                    await db.SaveChangesAsync(ct);
                },
                call.CancellationToken
            );

            return;
        }

        db.Effects.Add(new InboxCommandEffect { Id = call.Id });
        if (shape is CommandShape.OnlySavesSynchronously)
        {
#pragma warning disable CA1849 // The synchronous save path is the subject of the case.
            db.SaveChanges();
#pragma warning restore CA1849

            return;
        }

        await db.SaveChangesAsync(call.CancellationToken);
    }

    private static void _OneDelayedRetry(MessagingSetupBuilder setup) =>
        setup.DefaultFailurePolicy(policy => policy.Delayed(1, TimeSpan.FromHours(1), TimeSpan.FromHours(1)));

    private async Task<ServiceProvider> _BuildProviderAsync(
        CommandState state,
        Action<MessagingSetupBuilder> configure,
        bool pooled = false
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(state);
        if (pooled)
        {
            services.AddHeadlessDbContextPool<InboxCommandDbContext>(ConfigureContext);
        }
        else
        {
            services.AddHeadlessDbContext<InboxCommandDbContext>(ConfigureContext);
        }

        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            configure(setup);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(InboxCommandMessage.Topic, MessageLanes.Bus);
            messaging.Message(InboxCommandNotice.Topic, MessageLanes.Bus);
            messaging.AddModule<InboxCommandModule>();
        });

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        await using var scope = provider.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<InboxCommandDbContext>()
            .Database.ExecuteSqlRawAsync(CreateEffectsTableSql, AbortToken);

        return provider;
    }

    private static ConsumerExecutorDescriptor _GetDescriptor(ServiceProvider provider) =>
        provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(descriptors => descriptors)
            .Single(descriptor => string.Equals(descriptor.MessageName, _MessageName, StringComparison.Ordinal));

    private static ValueTask<InboxAdmissionResult> _AdmitAsync(ServiceProvider provider, Guid id)
    {
        var descriptor = _GetDescriptor(provider);

        return provider
            .GetRequiredService<IDataStorage>()
            .AdmitReceivedMessageAsync(
                descriptor.MessageName,
                descriptor.ConsumerIdentity!,
                descriptor.MessageContractVersion!,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = new Message(
                        new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            [Headers.MessageId] = id.ToString(),
                            [Headers.MessageName] = descriptor.MessageName,
                            [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
                        },
                        new InboxCommandMessage(id)
                    ),
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                },
                cancellationToken: AbortToken
            );
    }

    private static async Task<OperateResult> _ExecuteAsync(ServiceProvider provider, MediumMessage message)
    {
        await using var dispatchScope = provider.CreateAsyncScope();

        return await provider
            .GetRequiredService<ISubscribeExecutor>()
            .ExecuteAsync(message, dispatchScope.ServiceProvider, _GetDescriptor(provider), AbortToken);
    }

    private static async Task<bool> _IsStoredAsync(ServiceProvider provider, Guid id)
    {
        await using var scope = provider.CreateAsyncScope();

        return await scope
            .ServiceProvider.GetRequiredService<InboxCommandDbContext>()
            .Effects.AnyAsync(effect => effect.Id == id, AbortToken);
    }

    public enum CommandShape
    {
        OpensABlock,
        OnlySaves,
        OnlySavesSynchronously,
    }

    public enum CommandFailure
    {
        Throws,
        ReturnsAPassingError,
    }

    public enum ContextSource
    {
        Scope,
        PooledScope,
        PooledFactory,
    }

    public sealed record InboxCommandMessage(Guid Id)
    {
        public static readonly SignalTopic<InboxCommandMessage> Topic = new("tests.inbox-command");
    }

    public sealed record InboxCommandNotice(Guid Id)
    {
        public static readonly SignalTopic<InboxCommandNotice> Topic = new("tests.inbox-command.notice");
    }

    public sealed class InboxCommandEffect
    {
        public Guid Id { get; set; }
    }

    public sealed class InboxCommandDbContext(DbContextOptions<InboxCommandDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<InboxCommandEffect> Effects => Set<InboxCommandEffect>();

        public override string? DefaultSchema => null;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<InboxCommandEffect>(entity =>
            {
                entity.ToTable("InboxCommandEffects").HasKey(effect => effect.Id);
                entity.Property(effect => effect.Id).ValueGeneratedNever();
            });
            base.OnModelCreating(modelBuilder);
        }
    }

    public sealed class CommandFailedException() : Exception("The consumer failed after its command ran.");

    /// <summary>One handler entry: what the attempt's scope and consume context gave the consumer.</summary>
    public sealed record CommandCall(
        IServiceProvider Services,
        IUnitOfWork? UnitOfWork,
        Guid Id,
        int Entry,
        CancellationToken CancellationToken
    )
    {
        public InboxCommandDbContext Db => Services.GetRequiredService<InboxCommandDbContext>();

        public IUnitOfWorkFactory UnitOfWorkFactory => Services.GetRequiredService<IUnitOfWorkFactory>();
    }

    public sealed class CommandState
    {
        private int _entries;

        public Guid Id { get; } = Guid.NewGuid();

        public required Func<CommandCall, Task> Handler { get; init; }

        public Func<CommandCall, Task> NoticeHandler { get; init; } = static _ => Task.CompletedTask;

        public int Entries => _entries;

        public int Enter() => Interlocked.Increment(ref _entries);
    }

    public sealed class InboxCommandModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(InboxCommandMessage.Topic);
            catalog.AddTopic(InboxCommandNotice.Topic);

            catalog.AddBusConsumer<InboxCommandConsumer, InboxCommandMessage>(
                "tests.inbox-command.consumer",
                everyInstance: false,
                TestConsumerDispatch.FromServices<InboxCommandConsumer, InboxCommandMessage>()
            );
            catalog.AddBusConsumer<InboxCommandNoticeConsumer, InboxCommandNotice>(
                "tests.inbox-command.notice-consumer",
                everyInstance: true,
                TestConsumerDispatch.FromServices<InboxCommandNoticeConsumer, InboxCommandNotice>()
            );
        }
    }

    public sealed class InboxCommandConsumer(IServiceProvider services, CommandState state)
        : IConsume<InboxCommandMessage>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<InboxCommandMessage> context,
            CancellationToken cancellationToken
        )
        {
            await state.Handler(
                new CommandCall(services, context.UnitOfWork, context.Message.Id, state.Enter(), cancellationToken)
            );

            return Result.Success;
        }
    }

    public sealed class InboxCommandNoticeConsumer(IServiceProvider services, CommandState state)
        : IConsume<InboxCommandNotice>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<InboxCommandNotice> context,
            CancellationToken cancellationToken
        )
        {
            await state.NoticeHandler(
                new CommandCall(services, context.UnitOfWork, context.Message.Id, Entry: 1, cancellationToken)
            );

            return Result.Success;
        }
    }
}
