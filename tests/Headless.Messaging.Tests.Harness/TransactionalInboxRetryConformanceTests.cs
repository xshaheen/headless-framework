// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using Tests.Guarantees;
using Tests.Toxiproxy;

namespace Tests;

/// <summary>Verifies EF retries cannot replay a reserved inbox attempt against real relational storage.</summary>
public abstract class TransactionalInboxRetryConformanceTests : TestBase
{
    private const string _BatchFlushMessageName = "tests.inbox-batch-flush";

    protected abstract void ConfigureContext(DbContextOptionsBuilder options);

    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    protected abstract string CreateEffectsTableSql { get; }

    /// <summary>
    /// Gets the host port the database container publishes, so a test can put a Toxiproxy route in front of it, or
    /// <see langword="null"/> when the leaf cannot route its database.
    /// </summary>
    protected virtual int? DatabaseHostPort => null;

    /// <summary>
    /// Configures the context like <see cref="ConfigureContext"/>, but connecting through <paramref name="host"/> and
    /// <paramref name="port"/>. The EF-registered storage reads its connection from the context, so it follows.
    /// </summary>
    protected virtual void ConfigureContextThrough(DbContextOptionsBuilder options, string host, int port) =>
        throw new NotSupportedException("This leaf cannot route its database through a proxy.");

    [Theory]
    [InlineData(FailurePoint.BeforeEntry)]
    [InlineData(FailurePoint.Handler)]
    [InlineData(FailurePoint.SaveChanges)]
    [InlineData(FailurePoint.BeforeCommit)]
    [InlineData(FailurePoint.AfterCommit)]
    [InlineData(FailurePoint.Rollback)]
    [InlineData(FailurePoint.Disposal)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_retry_only_before_handler_entry_and_recover_with_a_new_fence(FailurePoint failurePoint)
    {
        var fault = new FaultState(failurePoint);
        await using var provider = _CreateProvider(options =>
        {
            ConfigureContext(options);
            options.ReplaceService<IExecutionStrategyFactory, OneShotRetryExecutionStrategyFactory>();
            options.AddInterceptors(
                new TransactionFaultInterceptor(fault),
                new SaveFaultInterceptor(fault),
                new DisposalFaultInterceptor(fault)
            );
        });
        var storage = await _InitStorageAsync(provider);
        var id = Guid.NewGuid();
        var (message, admit) = await _AdmitAndLeaseAsync(
            storage,
            "tests.inbox-retry",
            "tests.inbox-retry.consumer",
            id
        );

        var handlerEntries = 0;
        fault.Armed = true;
        var error = await _ExecuteAttemptAsync(provider, message, async (db, _, ct) =>
        {
            handlerEntries++;
            await db.Effects.AddAsync(new InboxRetryEffect { Id = id }, ct);
            fault.ThrowOnce(FailurePoint.Handler);
            if (failurePoint is FailurePoint.Disposal)
            {
                throw new InvalidOperationException("Trigger transaction disposal without committing.");
            }
        });
        fault.Armed = false;

        handlerEntries.Should().Be(1, "only persisted Messaging recovery may enter another handler attempt");
        fault.Injected.Should().BeTrue();
        fault.TransactionStarts.Should().Be(failurePoint is FailurePoint.BeforeEntry ? 2 : 1);
        var committed = failurePoint is FailurePoint.BeforeEntry or FailurePoint.AfterCommit;
        if (committed)
        {
            error.Should().BeNull("a pre-entry retry is safe and a durable commit is resolved by its probe");
        }
        else
        {
            error.Should().NotBeNull();
        }

        (await _CountEffectsAsync(provider, id)).Should().Be(committed ? 1 : 0);
        (await admit())
            .Disposition.Should()
            .Be(committed ? InboxAdmissionDisposition.SucceededDuplicate : InboxAdmissionDisposition.InFlightDuplicate);
        if (committed)
        {
            return;
        }

        if (failurePoint is FailurePoint.BeforeCommit)
        {
            error.Should().BeOfType<UncommittedInboxCommitException>();
            message.Lease.State.Should().Be(RowLeaseState.Active);
            (
                await storage.ChangeReceiveRetryStateAsync(
                    message,
                    StatusName.Failed,
                    MessageContentWrite.Preserve,
                    retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                    keepLease: false,
                    originalRetries: message.Retries,
                    originalInlineAttempts: message.InlineAttempts,
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeTrue("a rolled-back commit restores the active lease so fenced failure handling succeeds at once");
        }
        else
        {
            // The failed attempt returns to Messaging, which persists retry state before a later pickup.
            (
                await storage.ChangeReceiveStateAsync(
                    message,
                    StatusName.Failed,
                    retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                    cancellationToken: AbortToken
                )
            )
                .Should()
                .BeTrue();
        }
        var recovered = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)).Single(
            candidate => candidate.StorageId == message.StorageId
        );
        recovered.InboxAttemptFence!.AttemptId.Should().NotBe(message.InboxAttemptFence!.AttemptId);
        (await _ExecuteAttemptAsync(provider, message, (_, _, _) => Task.CompletedTask))
            .Should()
            .BeOfType<StaleInboxAttemptException>();

        var originalInlineAttempts = recovered.InlineAttempts++;
        (await storage.ReserveReceiveAttemptAsync(recovered, originalInlineAttempts, AbortToken)).Should().BeTrue();
        (await _ExecuteAttemptAsync(provider, recovered, async (db, _, ct) =>
            {
                handlerEntries++;
                await db.Effects.AddAsync(new InboxRetryEffect { Id = id }, ct);
            }))
            .Should()
            .BeNull();

        handlerEntries.Should().Be(2);
        (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.SucceededDuplicate);
        (await _CountEffectsAsync(provider, id)).Should().Be(1);
    }

    [Fact]
    public async Task should_report_a_pre_entry_fault_that_outlasts_the_execution_strategy_as_never_started()
    {
        // given: every transaction start fails, and the execution strategy replays an attempt only once
        var transactionStarts = 0;
        await using var provider = _CreateProvider(options =>
        {
            ConfigureContext(options);
            options.ReplaceService<IExecutionStrategyFactory, OneShotRetryExecutionStrategyFactory>();
            options.AddInterceptors(new PersistentBeginFaultInterceptor(() => transactionStarts++));
        });
        var storage = await _InitStorageAsync(provider, createEffectsTable: false);
        var (message, _) = await _AdmitAndLeaseAsync(
            storage,
            "tests.inbox-pre-entry",
            "tests.inbox-pre-entry.consumer",
            Guid.NewGuid()
        );

        // when
        var handlerEntries = 0;
        var error = await _ExecuteAttemptAsync(provider, message, (_, _, _) =>
        {
            handlerEntries++;
            return Task.CompletedTask;
        });

        // then: the strategy saw the raw fault and replayed it, and the executor is told the handler never ran; EF
        // reports a fault that outlasts its strategy as RetryLimitExceededException around the last raw fault
        transactionStarts.Should().Be(2);
        handlerEntries.Should().Be(0);
        error
            .Should()
            .BeOfType<InboxAttemptNotStartedException>()
            .Which.InnerException.Should()
            .BeOfType<RetryLimitExceededException>()
            .Which.InnerException.Should()
            .BeOfType<RetryableInboxException>();
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_report_success_when_the_drain_faults_after_a_durable_commit()
    {
        // A post-commit drain fault (an OnCompleted callback throwing once the unit is Completed) must not turn a
        // durably committed attempt into a failed one: the retry machinery would re-invoke the consumer and then
        // record the message as failed against a row that already succeeded.
        var fault = new FaultState(FailurePoint.BeforeEntry);
        await using var provider = _CreateProvider(options =>
        {
            ConfigureContext(options);
            options.AddInterceptors(new TransactionFaultInterceptor(fault));
        });
        var storage = await _InitStorageAsync(provider);
        var id = Guid.NewGuid();
        var (message, admit) = await _AdmitAndLeaseAsync(
            storage,
            "tests.inbox-drain",
            "tests.inbox-drain.consumer",
            id
        );

        var handlerEntries = 0;
        var drainAttempts = 0;
        var error = await _ExecuteAttemptAsync(provider, message, async (db, unitOfWork, ct) =>
        {
            handlerEntries++;
            unitOfWork.Should().NotBeNull("the runner enlists its transaction for the handler's duration");
            unitOfWork.OnCompleted(() =>
            {
                drainAttempts++;
                throw new InvalidOperationException("drain down");
            });
            await db.Effects.AddAsync(new InboxRetryEffect { Id = id }, ct);
        });

        error.Should().BeNull("the row is durable; the drain fault is logged, never reported as an attempt failure");
        handlerEntries.Should().Be(1);
        drainAttempts.Should().Be(1, "the drain ran exactly once — no second CompleteAsync after the fault");
        (await _CountEffectsAsync(provider, id)).Should().Be(1);
        (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.SucceededDuplicate);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_fail_the_attempt_when_a_joined_block_returned_an_error_the_consumer_ignored()
    {
        // given
        await using var provider = _CreateProvider(ConfigureContext);
        var storage = await _InitStorageAsync(provider);
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var id = Guid.NewGuid();
        var (message, admit) = await _AdmitAndLeaseAsync(
            storage,
            "tests.inbox-refused",
            "tests.inbox-refused.consumer",
            id
        );
        Error refused = new ConflictError("test:refused", "The command refused.");
        UnitOfWorkFailure? failure = null;
        bool? currentTransactionClearedInOnFailed = null;

        // when: the consumer writes, calls a command that fails, and returns as if nothing happened. The command leaves a
        // row the database would reject, so a flush before the check would hide the refusal behind a constraint fault.
        var error = await _ExecuteAttemptAsync(provider, message, async (db, unitOfWork, ct) =>
        {
            unitOfWork.OnFailed(f =>
            {
                failure = f;
                currentTransactionClearedInOnFailed = db.Database.CurrentTransaction is null;
                return ValueTask.CompletedTask;
            });
            var effect = new InboxRetryEffect { Id = id };
            await db.Effects.AddAsync(effect, ct);
            await db.SaveChangesAsync(ct);
            _ = await factory.RunAsync<Result>(
                db,
                async (_, joinedCt) =>
                {
                    db.Entry(effect).State = EntityState.Detached;
                    await db.Effects.AddAsync(new InboxRetryEffect { Id = id }, joinedCt);

                    return refused;
                },
                ct
            );
        });

        // then: nothing committed, OnFailed observed RolledBack after the transaction ended, and the row stays live
        error.Should().BeOfType<UnitOfWorkRollbackOnlyException>().Which.Error.Should().BeSameAs(refused);
        failure.Should().NotBeNull();
        failure!.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        currentTransactionClearedInOnFailed.Should().BeTrue();
        (await _CountEffectsAsync(provider, id)).Should().Be(0);
        (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        (
            await storage.ChangeReceiveStateAsync(
                message,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    [Guarantee("MSG-INBOX-06")]
    public async Task should_resolve_a_commit_whose_reply_is_lost_as_committed_without_running_the_handler_again()
    {
        if (DatabaseHostPort is not { } databaseHostPort)
        {
            Assert.Skip("This leaf cannot route its database through a proxy.");
            return;
        }

        // given: the context, and the storage that reads its connection from it, reach the database through a route
        // that can drop the database's replies
        await using var route = await ToxiproxyDatabaseRoute.StartAsync(databaseHostPort, AbortToken);
        var replyCut = new CommitReplyCut(route.Proxy);
        await using var provider = _CreateProvider(
            options =>
            {
                ConfigureContextThrough(options, route.Proxy.Host, route.Proxy.Port);
                options.AddInterceptors(replyCut);
            },
            commandTimeout: TimeSpan.FromSeconds(5)
        );
        var storage = await _InitStorageAsync(provider);
        var id = Guid.NewGuid();
        var (message, admit) = await _AdmitAndLeaseAsync(
            storage,
            "tests.inbox-lost-reply",
            "tests.inbox-lost-reply.consumer",
            id
        );

        // when: the attempt's commit reaches the database, but the database's reply to it never arrives
        var handlerEntries = 0;
        replyCut.Armed = true;
        var error = await _ExecuteAttemptAsync(provider, message, async (db, _, ct) =>
        {
            handlerEntries++;
            await db.Effects.AddAsync(new InboxRetryEffect { Id = id }, ct);
        });

        // then: the client saw its commit fail, and the attempt still resolved as the success it was
        replyCut
            .CommitFailures.Should()
            .ContainSingle("the route must cut the commit's reply, or this test proves nothing");
        error.Should().BeNull("the commit probe finds the durable commit, so the attempt reports success");
        handlerEntries.Should().Be(1);
        (await _CountEffectsAsync(provider, id))
            .Should()
            .Be(1, "the handler's effect committed once and was not written again");

        // and: a redelivery of the message is a duplicate of the succeeded attempt, not a second run
        (await admit()).Disposition.Should().Be(InboxAdmissionDisposition.SucceededDuplicate);
    }

    private ServiceProvider _CreateProvider(
        Action<DbContextOptionsBuilder> configureDb,
        TimeSpan? commandTimeout = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<InboxRetryDbContext>(configureDb);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorage(setup);
            setup.Options.CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(1);
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<IDataStorage> _InitStorageAsync(ServiceProvider provider, bool createEffectsTable = true)
    {
        var storage = provider.GetRequiredService<IDataStorage>();
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        if (createEffectsTable)
        {
            await using var setupScope = provider.CreateAsyncScope();
            var db = setupScope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
            await db.Database.ExecuteSqlRawAsync(CreateEffectsTableSql, AbortToken);
        }

        return storage;
    }

    private static async Task<(MediumMessage Message, Func<ValueTask<InboxAdmissionResult>> Admit)> _AdmitAndLeaseAsync(
        IDataStorage storage,
        string messageName,
        string consumerIdentity,
        Guid id
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id.ToString(),
                [Headers.MessageName] = messageName,
                [Headers.ConsumerIdentity] = consumerIdentity,
            },
            id
        );
        ValueTask<InboxAdmissionResult> admit() =>
            storage.AdmitReceivedMessageAsync(
                messageName,
                consumerIdentity,
                "v1",
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = origin,
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                },
                cancellationToken: AbortToken
            );

        var admission = await admit();
        admission.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        var message = admission.Message;
        var originalInlineAttempts = message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                message,
                TimeSpan.FromMinutes(1),
                originalInlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        return (message, admit);
    }

    private static async Task<Exception?> _ExecuteAttemptAsync(
        ServiceProvider provider,
        MediumMessage message,
        Func<InboxRetryDbContext, IUnitOfWork, CancellationToken, Task> handler
    )
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
        var runner = scope.ServiceProvider.GetRequiredService<IInboxTransactionRunner>();
        return await Record.ExceptionAsync(() =>
            runner.ExecuteAsync(message, (unitOfWork, ct) => handler(db, unitOfWork, ct), AbortToken)
        );
    }

    private static async Task<int> _CountEffectsAsync(ServiceProvider provider, Guid id)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<InboxRetryDbContext>()
            .Effects.CountAsync(effect => effect.Id == id, AbortToken);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_a_batchs_writes_completions_and_failed_row_retry_in_one_transaction()
    {
        // given: three rows leased and reserved in one store call
        await using var provider = await _BuildBatchProviderAsync(clock: null);
        var storage = provider.GetRequiredService<IDataStorage>();
        var rows = await _AdmitBatchAsync(storage, "tests.inbox-batch", 3);
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, TimeSpan.FromMinutes(1), AbortToken))
            .Should()
            .OnlyContain(static result => result.IsApplied);

        // when: the handler writes an effect per row, consumes two, and fails the third
        await using (var attemptScope = provider.CreateAsyncScope())
        {
            var db = attemptScope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
            await attemptScope
                .ServiceProvider.GetRequiredService<IInboxTransactionRunner>()
                .ExecuteBatchAsync(
                    rows,
                    async (_, ct) =>
                    {
                        foreach (var row in rows)
                        {
                            await db.Effects.AddAsync(new InboxRetryEffect { Id = row.StorageId }, ct);
                        }

                        return new InboxBatchSettlement([rows[0], rows[1]], [_RetryChange(rows[2])]);
                    },
                    AbortToken
                );
        }

        // then: the handler's writes, both completions, and the failed row's retry all committed
        await _AssertEffectsAsync(provider, rows, expected: 1);
        var monitoring = storage.GetMonitoringApi();
        (await monitoring.GetReceivedMessageAsync(rows[0].StorageId, AbortToken))!
            .StatusName.Should()
            .Be(StatusName.Succeeded);
        (await monitoring.GetReceivedMessageAsync(rows[1].StorageId, AbortToken))!
            .StatusName.Should()
            .Be(StatusName.Succeeded);
        var failed = await monitoring.GetReceivedMessageAsync(rows[2].StorageId, AbortToken);
        failed!.StatusName.Should().NotBe(StatusName.Succeeded);
        failed.Retries.Should().Be(1);
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_none_of_a_batch_when_a_joined_block_returned_an_error_for_one_row()
    {
        // given
        await using var provider = await _BuildBatchProviderAsync(clock: null);
        var storage = provider.GetRequiredService<IDataStorage>();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        var rows = await _AdmitBatchAsync(storage, "tests.inbox-batch-refused", 3);
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, TimeSpan.FromMinutes(1), AbortToken))
            .Should()
            .OnlyContain(static result => result.IsApplied);
        Error refused = new ConflictError("test:refused", "The command refused.");

        // when: the command for the second row fails, and the handler reports every row as consumed
        Exception? error;
        await using (var attemptScope = provider.CreateAsyncScope())
        {
            var db = attemptScope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
            error = await Record.ExceptionAsync(() =>
                attemptScope
                    .ServiceProvider.GetRequiredService<IInboxTransactionRunner>()
                    .ExecuteBatchAsync(
                        rows,
                        async (unit, ct) =>
                        {
                            foreach (var row in rows)
                            {
                                _ = await factory.RunAsync<Result>(
                                    db,
                                    async (_, joinedCt) =>
                                    {
                                        await db.Effects.AddAsync(
                                            new InboxRetryEffect { Id = row.StorageId },
                                            joinedCt
                                        );

                                        return row == rows[1] ? refused : Result.Success;
                                    },
                                    ct
                                );
                            }

                            return new InboxBatchSettlement(rows, []);
                        },
                        AbortToken
                    )
            );
        }

        // then: the rows share one transaction, so one refused command takes the whole batch back
        error.Should().BeOfType<UnitOfWorkRollbackOnlyException>().Which.Error.Should().BeSameAs(refused);
        await _AssertEffectsAsync(provider, rows, expected: 0);
        foreach (var row in rows)
        {
            (await storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken))!
                .StatusName.Should()
                .NotBe(StatusName.Succeeded);
        }
    }

    [Fact]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_commit_none_of_a_batch_when_its_handler_throws()
    {
        // given
        await using var provider = await _BuildBatchProviderAsync(clock: null);
        var storage = provider.GetRequiredService<IDataStorage>();
        var rows = await _AdmitBatchAsync(storage, "tests.inbox-batch-throw", 3);
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, TimeSpan.FromMinutes(1), AbortToken))
            .Should()
            .OnlyContain(static result => result.IsApplied);

        // when
        Exception? error;
        await using (var attemptScope = provider.CreateAsyncScope())
        {
            var db = attemptScope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
            error = await Record.ExceptionAsync(() =>
                attemptScope
                    .ServiceProvider.GetRequiredService<IInboxTransactionRunner>()
                    .ExecuteBatchAsync(
                        rows,
                        async (_, ct) =>
                        {
                            foreach (var row in rows)
                            {
                                await db.Effects.AddAsync(new InboxRetryEffect { Id = row.StorageId }, ct);
                            }

                            throw new InvalidOperationException("The batch handler failed after writing.");
                        },
                        AbortToken
                    )
            );
        }

        // then: the handler's writes rolled back and no row completed
        error.Should().BeOfType<InvalidOperationException>();
        await _AssertEffectsAsync(provider, rows, expected: 0);
        foreach (var row in rows)
        {
            (await storage.GetMonitoringApi().GetReceivedMessageAsync(row.StorageId, AbortToken))!
                .StatusName.Should()
                .NotBe(StatusName.Succeeded);
        }
    }

    [Fact]
    public async Task should_grant_and_renew_batch_leases_on_the_database_clock()
    {
        // given: a node whose clock runs ten minutes ahead of the database. The bulk lease and renewal run as raw
        // commands on the storage's connection, which an EF interceptor never sees, so the database owning their
        // clock is proven by outcome: each deadline lands one lease after the database's clock, not the node's.
        await using var provider = await _BuildBatchProviderAsync(new AheadTimeProvider(TimeSpan.FromMinutes(10)));
        var storage = provider.GetRequiredService<IDataStorage>();
        var rows = await _AdmitBatchAsync(storage, "tests.inbox-batch-clock", 3);

        // when
        (await storage.LeaseReceivesAndReserveAttemptsAsync(rows, TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .OnlyContain(static result => result.IsApplied);
        var leasedUntil = await _LockedUntilAsync(storage, "tests.inbox-batch-clock");
        // wall-clock: the database container runs on this host's clock, which the skewed node clock must not replace
        var afterLease = TimeProvider.System.GetUtcNow();
        (await storage.RenewReceiveLeasesAsync(rows, TimeSpan.FromMinutes(7), AbortToken))
            .Should()
            .OnlyContain(static result => result.IsApplied);
        var renewedUntil = await _LockedUntilAsync(storage, "tests.inbox-batch-clock");
        // wall-clock: the database container runs on this host's clock, which the skewed node clock must not replace
        var afterRenew = TimeProvider.System.GetUtcNow();

        // then
        leasedUntil.Should().HaveCount(3).And.OnlyContain(until => _Near(until, afterLease + TimeSpan.FromMinutes(5)));
        renewedUntil.Should().HaveCount(3).And.OnlyContain(until => _Near(until, afterRenew + TimeSpan.FromMinutes(7)));
    }

    // A rehearsal meets the flush fault first, and must settle the rows as an attempt without one does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Guarantee("MSG-CONSUME-08")]
    public async Task should_hand_a_batch_back_uncharged_while_its_writes_fail_to_flush_and_charge_it_past_the_pre_entry_bound(
        bool rehearses
    )
    {
        // given: the batch handler's writes fail to flush with a transient fault on every pass, and a charged attempt
        // waits for its delayed retry. The hand-backs allowed before the attempt is charged are the host's resolved
        // bound, so the test walks it to its end.
        var flushFault = new TransientFlushFault();
        var state = new BatchFlushState();
        await using var provider = await _BuildBatchExecutorProviderAsync(flushFault, state, rehearses);
        var bound = provider.GetRequiredService<IOptions<MessagingOptions>>().Value.RetryPolicy.MaxPreEntryFailures;
        bound.Should().BePositive("a bound of zero charges the first pass and leaves no hand-back to prove");
        var storage = provider.GetRequiredService<IDataStorage>();
        var descriptor = _BatchDescriptor(provider);
        var ids = new List<Guid>();
        var rows = new List<MediumMessage>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            var admission = await _AdmitBatchMemberAsync(storage, descriptor, id);
            admission.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            ids.Add(id);
            rows.Add(admission.Message);
        }

        for (var pass = 1; pass <= bound; pass++)
        {
            // when: the handler runs, and the runner's flush of its writes fails
            await _ExecuteBatchAsync(provider, descriptor, rows);

            // then: the attempt went back unspent, counted toward the bound, with no row left leased
            state.Entries.Should().Be(pass);
            flushFault
                .Faults.Should()
                .Be(pass, "every pass must reach the runner's flush, or this test proves nothing");
            foreach (var id in ids)
            {
                var stored = await _StoredBatchMemberAsync(storage, descriptor, id);
                stored.Retries.Should().Be(0, "a handed-back attempt charges no row");
                stored.PreEntryFailures.Should().Be(pass);
                stored.NextRetryAt.Should().NotBeNull();
                stored.Lease.State.Should().NotBe(RowLeaseState.Active);
            }

            await _AssertNoEffectsAsync(provider, ids);
        }

        // when: the fault is still there on the pass after the bound
        await _ExecuteBatchAsync(provider, descriptor, rows);

        // then: the attempt is charged, so the rows move toward their retry budget, and none of the handler's writes
        // ever committed
        state.Entries.Should().Be(bound + 1);
        flushFault.Faults.Should().Be(bound + 1);
        foreach (var id in ids)
        {
            var stored = await _StoredBatchMemberAsync(storage, descriptor, id);
            stored.Retries.Should().Be(1);
            stored.PreEntryFailures.Should().Be(bound);
            stored.NextRetryAt.Should().NotBeNull();
            stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        }

        await _AssertNoEffectsAsync(provider, ids);
    }

    // Far tighter than the node's ten-minute skew, and loose enough for container start-up and a slow runner.
    private static bool _Near(DateTimeOffset actual, DateTimeOffset expected) =>
        (actual - expected).Duration() < TimeSpan.FromMinutes(1);

    private async Task<ServiceProvider> _BuildBatchProviderAsync(TimeProvider? clock)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        services.AddDbContext<InboxRetryDbContext>(ConfigureContext);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorage(setup);
            setup.Options.CommandTimeout = TimeSpan.FromSeconds(5);
        });
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        await using var setupScope = provider.CreateAsyncScope();
        await setupScope
            .ServiceProvider.GetRequiredService<InboxRetryDbContext>()
            .Database.ExecuteSqlRawAsync(CreateEffectsTableSql, AbortToken);

        return provider;
    }

    // A host that runs the real batch executor over the EF runner, whose flush of the handler's writes goes through
    // the fault.
    private async Task<ServiceProvider> _BuildBatchExecutorProviderAsync(
        TransientFlushFault flushFault,
        BatchFlushState state,
        bool rehearses
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (rehearses)
        {
            services.AddSingleton<IHostEnvironment>(
                new HostingEnvironment { EnvironmentName = Headless.EnvironmentNames.Test }
            );
            services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);
        }

        services.AddSingleton(state);
        services.AddDbContext<InboxRetryDbContext>(options =>
        {
            ConfigureContext(options);
            options.AddInterceptors(flushFault);
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorage(setup);
            setup.Options.CommandTimeout = TimeSpan.FromSeconds(5);
            setup.DefaultFailurePolicy(policy => policy.Delayed(1, TimeSpan.FromHours(1), TimeSpan.FromHours(1)));
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(InboxRetryBatchMessage.Topic, MessageLanes.Bus);
            messaging.AddModule<InboxRetryBatchModule>();
        });

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.ApplyMessagingSchemaAsync(AbortToken);
        await using var setupScope = provider.CreateAsyncScope();
        await setupScope
            .ServiceProvider.GetRequiredService<InboxRetryDbContext>()
            .Database.ExecuteSqlRawAsync(CreateEffectsTableSql, AbortToken);

        return provider;
    }

    private static ConsumerExecutorDescriptor _BatchDescriptor(IServiceProvider provider) =>
        provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static descriptors => descriptors)
            .Single();

    private static ValueTask<InboxAdmissionResult> _AdmitBatchMemberAsync(
        IDataStorage storage,
        ConsumerExecutorDescriptor descriptor,
        Guid id
    )
    {
        return storage.AdmitReceivedMessageAsync(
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
                    new InboxRetryBatchMessage(id)
                ),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken: AbortToken
        );
    }

    // A redelivery of a row still in flight is a read: it reports the stored counters, the lease, and the due time.
    private static async Task<MediumMessage> _StoredBatchMemberAsync(
        IDataStorage storage,
        ConsumerExecutorDescriptor descriptor,
        Guid id
    )
    {
        var duplicate = await _AdmitBatchMemberAsync(storage, descriptor, id);
        duplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        return duplicate.Message;
    }

    private static async Task _ExecuteBatchAsync(
        ServiceProvider provider,
        ConsumerExecutorDescriptor descriptor,
        List<MediumMessage> rows
    )
    {
        await provider
            .GetRequiredService<IConsumeBatchExecutor>()
            .ExecuteAsync(
                new ClosedConsumeBatch(descriptor, rows, TenantId: null, ConsumeBatchCompletion.Size),
                AbortToken
            );
    }

    private static async Task _AssertNoEffectsAsync(ServiceProvider provider, List<Guid> ids)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
        (await db.Effects.CountAsync(effect => ids.Contains(effect.Id), AbortToken))
            .Should()
            .Be(0, "the handler's writes never flushed, so none may commit");
    }

    private static async Task<List<MediumMessage>> _AdmitBatchAsync(IDataStorage storage, string name, int count)
    {
        var rows = new List<MediumMessage>(count);
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            var admission = await storage.AdmitReceivedMessageAsync(
                name,
                $"{name}.consumer",
                "v1",
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = new Message(
                        new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            [Headers.MessageId] = id.ToString(),
                            [Headers.MessageName] = name,
                            [Headers.ConsumerIdentity] = $"{name}.consumer",
                        },
                        id
                    ),
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                },
                cancellationToken: AbortToken
            );
            admission.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
            rows.Add(admission.Message);
        }

        return rows;
    }

    // The failure write a returned batch hands its runner for a failed row: one more retry, due in an hour.
    private static ReceiveRetryStateChange _RetryChange(MediumMessage row)
    {
        var originalRetries = row.Retries;
        var originalInlineAttempts = row.InlineAttempts;
        row.Retries++;
        row.InlineAttempts = 0;

        return new ReceiveRetryStateChange
        {
            Message = row,
            State = StatusName.Failed,
            ContentWrite = MessageContentWrite.Refresh,
            RetryDelay = RetryDelay.Exactly(TimeSpan.FromHours(1)),
            OriginalRetries = originalRetries,
            OriginalInlineAttempts = originalInlineAttempts,
        };
    }

    private static async Task _AssertEffectsAsync(ServiceProvider provider, List<MediumMessage> rows, int expected)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InboxRetryDbContext>();
        foreach (var row in rows)
        {
            (await db.Effects.CountAsync(effect => effect.Id == row.StorageId, AbortToken)).Should().Be(expected);
        }
    }

    private static async Task<List<DateTimeOffset>> _LockedUntilAsync(IDataStorage storage, string name)
    {
        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = name,
                    PageSize = 10,
                },
                AbortToken
            );

        return [.. page.Items.Select(static row => row.LockedUntil ?? DateTimeOffset.MinValue)];
    }

    /// <summary>A node clock that runs ahead of the database's by a fixed amount.</summary>
    private sealed class AheadTimeProvider(TimeSpan ahead) : TimeProvider
    {
        // wall-clock: the skew is measured from the host clock the database container also runs on
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + ahead;
    }

    public enum FailurePoint
    {
        BeforeEntry,
        Handler,
        SaveChanges,
        BeforeCommit,
        AfterCommit,
        Rollback,
        Disposal,
    }

    public sealed class RetryableInboxException() : Exception("Injected transient inbox failure.");

    public sealed class InboxRetryEffect
    {
        public Guid Id { get; set; }
    }

    // Retry fault injection needs a plain context, independent of the tenant-scope suite's service graph.
    public sealed class InboxRetryDbContext(DbContextOptions<InboxRetryDbContext> options) : DbContext(options)
    {
        public DbSet<InboxRetryEffect> Effects => Set<InboxRetryEffect>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<InboxRetryEffect>().ToTable("InboxScopeEffects").HasKey(effect => effect.Id);
    }

    private sealed class FaultState(FailurePoint failurePoint)
    {
        public bool Armed { get; set; }
        public bool Injected { get; private set; }
        public int TransactionStarts { get; set; }

        public void ThrowOnce(FailurePoint point)
        {
            if (Armed && !Injected && failurePoint == point)
            {
                Injected = true;
                throw new RetryableInboxException();
            }
        }

        public void FailCommitForRollback()
        {
            if (Armed && !Injected && failurePoint is FailurePoint.Rollback)
            {
                throw new InvalidOperationException("Trigger the rollback path before commit.");
            }
        }
    }

    private sealed class TransactionFaultInterceptor(FaultState fault) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            if (fault.Armed)
            {
                fault.TransactionStarts++;
                fault.ThrowOnce(FailurePoint.BeforeEntry);
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            fault.ThrowOnce(FailurePoint.BeforeCommit);
            fault.FailCommitForRollback();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            fault.ThrowOnce(FailurePoint.AfterCommit);
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            fault.ThrowOnce(FailurePoint.Rollback);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Drops the database's reply to the next commit. Requests still reach the database, so the commit lands; the reply
    /// is discarded and the route closes the connection a second later, which is what the client sees fail.
    /// </summary>
    private sealed class CommitReplyCut(ToxiproxyProxy proxy) : DbTransactionInterceptor
    {
        private const string _ToxicName = "lost-commit-reply";

        public bool Armed { get; set; }

        public List<Exception> CommitFailures { get; } = [];

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed)
            {
                await proxy.AddToxicAsync(
                    _ToxicName,
                    "timeout",
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["timeout"] = 1000 },
                    cancellationToken
                );
            }

            return result;
        }

        public override async Task TransactionFailedAsync(
            DbTransaction transaction,
            TransactionErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed && string.Equals(eventData.Action, "Commit", StringComparison.Ordinal))
            {
                Armed = false;
                CommitFailures.Add(eventData.Exception);
                // Only the commit's reply is lost: the runner's probe that follows must reach the database. The route
                // has this one proxy, so resetting its server lifts the toxic and nothing else.
                await proxy.ResetServerAsync(CancellationToken.None);
            }
        }
    }

    private sealed class PersistentBeginFaultInterceptor(Action onStart) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            onStart();
            throw new RetryableInboxException();
        }
    }

    private sealed class SaveFaultInterceptor(FaultState fault) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            fault.ThrowOnce(FailurePoint.SaveChanges);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DisposalFaultInterceptor(FaultState fault) : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            // EF closes the connection while disposing the failed transaction, outside the handler body.
            fault.ThrowOnce(FailurePoint.Disposal);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class OneShotRetryExecutionStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is RetryableInboxException;
    }

    private sealed class OneShotRetryExecutionStrategyFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new OneShotRetryExecutionStrategy(dependencies);
    }

    /// <summary>A fault the database reports as transient, as a dropped connection mid-flush is.</summary>
    public sealed class TransientFlushException()
        : DbException("Injected transient fault while flushing the handler's writes.")
    {
        public override bool IsTransient => true;
    }

    /// <summary>Fails every save of the context, which is how the EF runner flushes a handler's buffered writes.</summary>
    private sealed class TransientFlushFault : SaveChangesInterceptor
    {
        private int _faults;

        public int Faults => Volatile.Read(ref _faults);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _faults);
            throw new TransientFlushException();
        }
    }

    public sealed record InboxRetryBatchMessage(Guid Id)
    {
        public static readonly SignalTopic<InboxRetryBatchMessage> Topic = new("tests.inbox-batch-flush");
    }

    /// <summary>How many times the batch handler was entered.</summary>
    public sealed class BatchFlushState
    {
        private int _entries;

        public int Entries => Volatile.Read(ref _entries);

        public void RecordEntry() => Interlocked.Increment(ref _entries);
    }

    public sealed class InboxRetryBatchModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(InboxRetryBatchMessage.Topic);

            catalog.AddBusBatchConsumer<InboxRetryBatchConsumer, InboxRetryBatchMessage>(
                $"{_BatchFlushMessageName}.consumer",
                everyInstance: false,
                static (services, context, cancellationToken) =>
                    ActivatorUtilities
                        .CreateInstance<InboxRetryBatchConsumer>(services)
                        .ConsumeAsync((ConsumeBatchContext<InboxRetryBatchMessage>)context, cancellationToken)
            );
        }
    }

    /// <summary>
    /// Buffers one effect per member in the attempt's context and returns, leaving the runner to flush the writes.
    /// </summary>
    public sealed class InboxRetryBatchConsumer(InboxRetryDbContext db, BatchFlushState state)
        : IConsumeBatch<InboxRetryBatchMessage>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeBatchContext<InboxRetryBatchMessage> context,
            CancellationToken cancellationToken
        )
        {
            state.RecordEntry();
            foreach (var member in context.Messages)
            {
                await db.Effects.AddAsync(new InboxRetryEffect { Id = member.Message.Id }, cancellationToken);
            }

            return Result.Success;
        }
    }
}
