// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Context;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Npgsql;
using Tests.Fixture;

namespace Tests;

/// <summary>
/// Proves the save pipeline's unit-of-work contract against PostgreSQL: a pipeline-owned save enlists
/// its own transaction and drains after the commit; a save inside a caller-owned transaction requires the unit
/// that owns it; a unit bound to a factory-created context reaches the participants through the context binding;
/// and a participant that prevents retry routes the fault out of the execution strategy's replay.
/// </summary>
[Collection<HeadlessDbContextTestFixture>]
public sealed class HeadlessSaveChangesPipelineUnitOfWorkTests(HeadlessDbContextTestFixture fixture) : TestBase
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task should_drain_the_committed_unit_even_when_tracker_cleanup_faults(bool sync, bool trackerFault)
    {
        // given — no transaction on the context: the pipeline opens one and enlists it in the scope's unit of work.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("owned"));
        if (trackerFault)
        {
            db.ChangeTracker.StateChanged += static (_, args) =>
            {
                if (args is { OldState: EntityState.Added, NewState: EntityState.Unchanged })
                {
                    throw new InvalidOperationException("Tracker notification failed.");
                }
            };
        }

        // when
        var saved = await _SaveAsync(db, sync, AbortToken);

        // then — the handler and the outbox dispatcher saw the same observed unit over the pipeline's transaction,
        // the after-commit registration drained once, and the unit ended with the save.
        saved.Should().Be(1);
        evidence.HandlerCalls.Should().Be(1);
        evidence.HandlerUnit.Should().NotBeNull();
        var unitOfWork = evidence.HandlerUnit!;
        unitOfWork.Resource.Should().NotBeNull();
        unitOfWork.Resource!.IsOwned.Should().BeFalse("the pipeline commits; the unit only observes");
        evidence.HandlerTransaction.Should().BeSameAs(evidence.ContextTransaction);
        evidence.OutboxUnit.Should().BeSameAs(unitOfWork);
        evidence.Completed.Should().Be(1);
        evidence.Failed.Should().BeEmpty();
        unitOfWork.State.Should().Be(UnitOfWorkState.Completed);
        db.UnitOfWork().Should().BeNull("the pipeline's unit ends with the save");
        (await _CountProbesAsync(provider)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_run_async_callbacks_without_capturing_the_sync_saves_context(
        bool useSynchronizationContext
    )
    {
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        var completed = false;
        evidence.OnHandled = async (unit, _, _) =>
        {
            // Assert before yielding, so a capture regression fails before an exclusive scheduler can deadlock.
            TaskScheduler.Current.Should().BeSameAs(TaskScheduler.Default);
            await Task.Yield();
            unit!.OnCompleted(async () =>
            {
                TaskScheduler.Current.Should().BeSameAs(TaskScheduler.Default);
                await Task.Yield();
                completed = true;
            });
        };
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("synchronous"));

        if (useSynchronizationContext)
        {
            var previous = SynchronizationContext.Current;
            var context = new RecordingSynchronizationContext();

            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                db.SaveChanges().Should().Be(1);
                SynchronizationContext.Current.Should().BeSameAs(context);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            context.Posts.Should().Be(0);
        }
        else
        {
            var schedulers = new ConcurrentExclusiveSchedulerPair();

            try
            {
                await Task.Factory.StartNew(
                    () =>
                    {
                        SynchronizationContext.Current.Should().BeNull();
                        db.SaveChanges().Should().Be(1);
                    },
                    AbortToken,
                    TaskCreationOptions.DenyChildAttach,
                    schedulers.ExclusiveScheduler
                );
            }
            finally
            {
                schedulers.Complete();
                await schedulers.Completion;
            }
        }

        completed.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_roll_the_pipeline_owned_unit_back_when_the_outbox_dispatch_faults(bool sync)
    {
        // given — the outbox dispatcher faults after the handler registered its callbacks.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        evidence.OutboxFault = static () => new InvalidOperationException("outbox down");
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("faulted"));

        // when
        var act = async () => await _SaveAsync(db, sync, AbortToken);

        // then — the original fault surfaces, the unit rolled back (not abandoned), nothing drained, no row.
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("outbox down");
        evidence.Completed.Should().Be(0);
        evidence.Failed.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        db.UnitOfWork().Should().BeNull();
        (await _CountProbesAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_save_inside_the_caller_owned_unit_and_register_nothing(bool sync, bool complete)
    {
        // given — the developer began the unit on the context; its transaction is the caller-owned one.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await using (var unitOfWork = await factory.BeginAsync(db, AbortToken))
        {
            db.Probes.Add(_ProbeWithEvents("caller-owned"));

            // when — the save runs inside the developer's unit.
            await _SaveAsync(db, sync, AbortToken);

            // then — handler and outbox dispatcher saw that unit; nothing drained before the developer decides.
            evidence.HandlerUnit.Should().BeSameAs(unitOfWork);
            evidence.OutboxUnit.Should().BeSameAs(unitOfWork);
            evidence.Completed.Should().Be(0, "nothing drains before CompleteAsync");
            (await _CountProbesAsync(provider)).Should().Be(0, "not committed yet");

            if (complete)
            {
                await unitOfWork.CompleteAsync(AbortToken);
            }
        }

        if (complete)
        {
            evidence.Completed.Should().Be(1);
            evidence.Failed.Should().BeEmpty();
            (await _CountProbesAsync(provider)).Should().Be(1);
        }
        else
        {
            evidence.Completed.Should().Be(0);
            evidence.Failed.Should().Equal(UnitOfWorkFailureReason.Abandoned);
            (await _CountProbesAsync(provider)).Should().Be(0, "dispose without CompleteAsync rolls back");
        }

        db.UnitOfWork().Should().BeNull("a terminal unit is evicted from the context binding");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_throw_before_any_dispatch_when_a_caller_owned_transaction_has_no_unit_of_work(bool sync)
    {
        // given — a plain caller-owned transaction, no unit of work, and an integration event on the entity.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        db.Probes.Add(_ProbeWithEvents("un-enlisted"));

        // when
        var act = async () => await _SaveAsync(db, sync, AbortToken);

        // then — fails with the remedy before the domain-event drain and before the outbox dispatch.
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*IUnitOfWorkFactory.RunAsync(db, …)*"
        );
        evidence.HandlerCalls.Should().Be(0, "the guard runs before any domain-event dispatch");
        evidence.OutboxCalls.Should().Be(0, "the guard runs before any outbox dispatch");
        await transaction.RollbackAsync(AbortToken);
        (await _CountProbesAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_throw_when_the_scope_holds_only_a_resource_less_unit_of_work(bool sync)
    {
        // given — a resource-less unit coordinates nothing transactional and is not bound to the context: a
        // caller-owned transaction with integration events is refused the same way as with no unit at all.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await factory.RunAsync(
            async (root, _) =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
                db.Probes.Add(_ProbeWithEvents("resource-less"));

                // when
                var act = async () => await _SaveAsync(db, sync, AbortToken);

                // then — refused without side effects; the root itself is untouched and still completes.
                (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
                    "*IUnitOfWorkFactory.RunAsync(db, …)*"
                );
                evidence.HandlerCalls.Should().Be(0);
                evidence.OutboxCalls.Should().Be(0);
                root.State.Should().Be(UnitOfWorkState.Active);
                await transaction.RollbackAsync(AbortToken);
            },
            AbortToken
        );
        (await _CountProbesAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_save_plainly_under_a_caller_owned_transaction_without_integration_events(bool sync)
    {
        // given — ordinary EF usage: a caller-owned transaction and a save that only raises domain events needs
        // no unit of work; the guard is keyed on integration events.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        var probe = new PipelineProbe { Name = "plain" };
        probe.Emit(new ProbeSaved(probe));
        db.Probes.Add(probe);

        // when
        await _SaveAsync(db, sync, AbortToken);
        await transaction.CommitAsync(AbortToken);

        // then
        evidence.HandlerCalls.Should().Be(1);
        evidence.HandlerUnit.Should().BeNull("no unit of work is involved in a plain save");
        evidence.OutboxCalls.Should().Be(0);
        (await _CountProbesAsync(provider)).Should().Be(1);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_surface_the_fault_without_replay_when_a_participant_prevents_retry(bool sync, bool prevent)
    {
        // given — a retrying strategy that replays the marker exception once, and a handler that throws it on
        // its first call after (optionally) marking the unit non-replayable.
        await using var provider = await _BuildProviderAsync(configureOptions: static options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>()
        );
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        evidence.OnHandled = (unitOfWork, _, _) =>
        {
            if (prevent)
            {
                unitOfWork!.PreventRetry();
            }

            return evidence.HandlerCalls == 1 ? throw new TransientProbeException() : Task.CompletedTask;
        };
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("retry"));

        // when
        var act = async () => await _SaveAsync(db, sync, AbortToken);

        // then
        if (prevent)
        {
            await act.Should().ThrowAsync<TransientProbeException>("the strategy must not replay a prevented unit");
            evidence.HandlerCalls.Should().Be(1);
            evidence.Failed.Should().Equal(UnitOfWorkFailureReason.RolledBack);
            (await _CountProbesAsync(provider)).Should().Be(0);
        }
        else
        {
            await act.Should().NotThrowAsync();
            evidence.HandlerCalls.Should().Be(2, "the transient failure replayed the block with a fresh unit");
            evidence.Failed.Should().Equal(UnitOfWorkFailureReason.RolledBack);
            evidence.Completed.Should().Be(1);
            (await _CountProbesAsync(provider)).Should().Be(1);
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task should_not_rehearse_a_block_whose_save_dispatched_domain_events(bool emits, int expectedPasses)
    {
        // given: a Development or Test host, which runs a block it can repeat twice
        await using var provider = await _BuildProviderAsync(static services =>
        {
            services.AddSingleton<IHostEnvironment>(
                new HostingEnvironment { EnvironmentName = Headless.EnvironmentNames.Test }
            );
            services.Configure<UnitOfWorkRehearsalOptions>(static options => options.Enabled = true);
        });
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        var probe = emits ? _ProbeWithEvents("rehearsed") : null;
        var passes = 0;

        // when
        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (_, ct) =>
                {
                    passes++;
                    db.Probes.Add(probe ?? new PipelineProbe { Name = "rehearsed" });
                    await db.SaveChangesAsync(ct);
                },
                AbortToken
            );

        // then: the save emptied the emitter, so a second pass over it would commit the row without its messages
        passes.Should().Be(expectedPasses);
        evidence.HandlerCalls.Should().Be(emits ? 1 : 0);
        (await _CountProbesAsync(provider)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_replay_a_save_whose_command_ran_past_its_timeout(bool sync)
    {
        // given: Npgsql calls its own command timeout transient, so EF's retrying strategy would run the save again.
        await using var provider = await _BuildProviderAsync(configureOptions: options =>
            options.UseNpgsql(fixture.SqlConnectionString, static npgsql =>
                npgsql.EnableRetryOnFailure(1, TimeSpan.Zero, errorCodesToAdd: null)
            )
        );
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        evidence.OnHandled = static async (_, db, ct) =>
        {
            db.Database.SetCommandTimeout(1);
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM pg_sleep(30)", ct);
        };
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("timeout"));

        // when
        var act = async () => await _SaveAsync(db, sync, AbortToken);

        // then
        (await act.Should().ThrowAsync<NpgsqlException>()).Which.InnerException.Should().BeOfType<TimeoutException>();
        evidence.HandlerCalls.Should().Be(1);
        evidence.Failed.Should().Equal(UnitOfWorkFailureReason.RolledBack);
        (await _CountProbesAsync(provider)).Should().Be(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_reach_the_unit_bound_to_a_factory_created_context_during_the_save(bool sync, bool complete)
    {
        // given — the unit is begun on a context that owns its own (factory) scope; a handler resolved in that
        // scope reaches the unit through the context binding, since nothing ambient carries it.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        var contextFactory = provider.GetRequiredService<IDbContextFactory<PipelineTestDbContext>>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        await using var db = await contextFactory.CreateDbContextAsync(AbortToken);

        await factory.RunAsync(
            db,
            async (unitOfWork, _) =>
            {
                db.Probes.Add(_ProbeWithEvents("factory"));

                // when
                await _SaveAsync(db, sync, AbortToken);

                // then — the handler and the dispatcher saw the block's unit; the save leaves it open.
                evidence.HandlerUnit.Should().BeSameAs(unitOfWork, "the handler reads the unit bound to its context");
                evidence.OutboxUnit.Should().BeSameAs(unitOfWork);
                db.UnitOfWork().Should().BeSameAs(unitOfWork);

                if (!complete)
                {
                    await unitOfWork.RollbackAsync();
                }
            },
            AbortToken
        );

        if (complete)
        {
            evidence.Completed.Should().Be(1);
            (await _CountProbesAsync(provider)).Should().Be(1);
        }
        else
        {
            evidence.Failed.Should().Equal(UnitOfWorkFailureReason.RolledBack);
            evidence.Completed.Should().Be(0);
            (await _CountProbesAsync(provider)).Should().Be(0);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task should_reenter_the_pipeline_when_a_handler_saves_the_same_context(bool sync, bool viaFactory)
    {
        // given — the handler adds a second row and saves the same context from inside the drain. The nested save
        // uses the same sync/async mode as the outer one: the handler shape (a Task-returning hook) allows either —
        // a sync inner SaveChanges is just a non-async lambda returning an already-completed Task<int>.
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        evidence.OnHandled = async (_, db, ct) =>
        {
            if (evidence.HandlerCalls == 1)
            {
                db.Probes.Add(new PipelineProbe { Name = "nested" });
                await _SaveAsync(db, sync, ct);
            }
        };
        await using var scope = provider.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var db = viaFactory
            ? await provider
                .GetRequiredService<IDbContextFactory<PipelineTestDbContext>>()
                .CreateDbContextAsync(AbortToken)
            : scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        async Task addAndSaveAsync(CancellationToken cancellationToken)
        {
            db.Probes.Add(_ProbeWithEvents("outer"));
            await _SaveAsync(db, sync, cancellationToken);
        }

        // when
        if (viaFactory)
        {
            await factory.RunAsync(db, (_, ct) => addAndSaveAsync(ct), AbortToken);
        }
        else
        {
            await addAndSaveAsync(AbortToken);
        }

        // then — the nested save re-entered the pipeline on the same unit without error; both rows are durable.
        // (The re-entered save re-collects the outer entity's still-pending domain event — its events clear only
        // when the outer save completes — so the handler runs again; that is the pipeline's replay-safe contract,
        // which is why the hook guards on the first call.)
        evidence.HandlerCalls.Should().BeGreaterThanOrEqualTo(1);
        (await _CountProbesAsync(provider)).Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_save_an_entity_a_handler_adds_without_saving(bool sync)
    {
        // given — the handler only tracks a second row; the drain must notice it after the handler ran, because the
        // snapshot taken before the handler cannot contain it
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<PipelineEvidence>();
        evidence.OnHandled = (_, db, _) =>
        {
            if (evidence.HandlerCalls == 1)
            {
                db.Probes.Add(new PipelineProbe { Name = "from-handler" });
            }

            return Task.CompletedTask;
        };
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        db.Probes.Add(_ProbeWithEvents("outer"));

        // when
        await _SaveAsync(db, sync, AbortToken);

        // then
        (await _CountProbesAsync(provider)).Should().Be(2);
    }

    #region Setup

    private async Task<ServiceProvider> _BuildProviderAsync(
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureOptions = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(fixture.Clock);
        services.AddSingleton<ICurrentTenant>(fixture.CurrentTenant);
        services.AddSingleton<ICurrentUser>(fixture.CurrentUser);
        services.AddSingleton<IGuidGenerator>(new SequentialGuidGenerator(SequentialGuidType.Version7));
        services.AddSingleton<PipelineEvidence>();
        services.AddScoped<IHeadlessOutboxDispatcher, EvidenceOutboxDispatcher>();
        services.AddDomainEventHandler<ProbeSaved, ProbeSavedHandler>();
        services
            .AddHeadlessDbContext<PipelineTestDbContext>(options =>
            {
                options.UseNpgsql(fixture.SqlConnectionString);
                configureOptions?.Invoke(options);
            })
            .AddDomainEvents();
        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // The fixture database is shared by the collection: recreate only this suite's table so the previous test's
        // rows never hide a failure.
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PipelineTestDbContext>();
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE IF EXISTS "PipelineProbes";""", AbortToken);
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);

        return provider;
    }

    // Dispatches through either DbContext.SaveChanges() or SaveChangesAsync() so every scenario can prove the sync
    // and async pipeline twins behave identically without duplicating assertions.
    private static Task<int> _SaveAsync(DbContext db, bool sync, CancellationToken ct)
    {
        if (sync)
        {
            return Task.FromResult(db.SaveChanges());
        }

        return db.SaveChangesAsync(ct);
    }

    private static PipelineProbe _ProbeWithEvents(string name)
    {
        var probe = new PipelineProbe { Name = name };
        probe.Emit(new ProbeSaved(probe));
        probe.EmitIntegration(new ProbeShipped(name));

        return probe;
    }

    private static async Task<int> _CountProbesAsync(ServiceProvider provider)
    {
        // A fresh scope and context: only committed rows are visible.
        await using var scope = provider.CreateAsyncScope();

        return await scope
            .ServiceProvider.GetRequiredService<PipelineTestDbContext>()
            .Probes.AsNoTracking()
            .CountAsync(AbortToken);
    }

    #endregion

    #region Test model

    private sealed record ProbeSaved(PipelineProbe Probe);

    private sealed record ProbeShipped(string Name);

    private sealed class TransientProbeException() : Exception("Simulated transient failure.");

    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            // Forward captured callbacks to the thread pool so this test detects the capture without hanging.
            Interlocked.Increment(ref _posts);
            base.Post(callback, state);
        }
    }

    private sealed class RetryOnceStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientProbeException;
    }

    private sealed class RetryOnceStrategyFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnceStrategy(dependencies);
    }

    /// <summary>Everything the participants observed, shared across scopes.</summary>
    private sealed class PipelineEvidence
    {
        public int HandlerCalls { get; set; }

        public int OutboxCalls { get; set; }

        public int Completed { get; set; }

        public List<UnitOfWorkFailureReason> Failed { get; } = [];

        public IUnitOfWork? HandlerUnit { get; set; }

        public IUnitOfWork? OutboxUnit { get; set; }

        public DbTransaction? HandlerTransaction { get; set; }

        public DbTransaction? ContextTransaction { get; set; }

        public Func<IUnitOfWork?, PipelineTestDbContext, CancellationToken, Task>? OnHandled { get; set; }

        public Func<Exception>? OutboxFault { get; set; }
    }

    /// <summary>
    /// Registers after-commit and failure callbacks on the unit bound to the handler's context — the shape a real
    /// participant (outbox writer, job writer) has.
    /// </summary>
    private sealed class ProbeSavedHandler(PipelineTestDbContext db, PipelineEvidence evidence)
        : IDomainEventHandler<ProbeSaved>
    {
        public async ValueTask HandleAsync(
            EventContext<ProbeSaved> context,
            CancellationToken cancellationToken = default
        )
        {
            evidence.HandlerCalls++;
            var current = db.UnitOfWork();
            evidence.HandlerUnit = current;
            evidence.HandlerTransaction = (current?.Resource as IRelationalUnitOfWorkResource)?.Transaction;
            evidence.ContextTransaction = db.Database.CurrentTransaction?.GetDbTransaction();

            current?.OnCompleted(() =>
            {
                evidence.Completed++;
                return ValueTask.CompletedTask;
            });
            current?.OnFailed(failure =>
            {
                evidence.Failed.Add(failure.Reason);
                return ValueTask.CompletedTask;
            });

            if (evidence.OnHandled is { } hook)
            {
                await hook(current, db, cancellationToken);
            }
        }
    }

    private sealed class EvidenceOutboxDispatcher(PipelineEvidence evidence) : IHeadlessOutboxDispatcher
    {
        public Task DispatchAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyList<EventContext<object>> integrationEvents,
            CancellationToken cancellationToken = default
        )
        {
            evidence.OutboxCalls++;
            evidence.OutboxUnit = unitOfWork;

            return evidence.OutboxFault is { } fault ? Task.FromException(fault()) : Task.CompletedTask;
        }

        public void Dispatch(IUnitOfWork unitOfWork, IReadOnlyList<EventContext<object>> integrationEvents)
        {
            DispatchAsync(unitOfWork, integrationEvents, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public sealed class PipelineProbe : AggregateRoot, IEntity<Guid>
    {
        public Guid Id { get; private init; }

        public required string Name { get; init; }

        public void Emit(object domainEvent) => AddDomainEvent(domainEvent);

        public void EmitIntegration(object integrationEvent) => AddIntegrationEvent(integrationEvent);

        public override IReadOnlyList<object> GetKeys() => [Id];
    }

    public sealed class PipelineTestDbContext(DbContextOptions<PipelineTestDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<PipelineProbe> Probes => Set<PipelineProbe>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<PipelineProbe>().ToTable("PipelineProbes");
        }
    }

    #endregion
}
