// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Tests.Capabilities;
using Tests.Guarantees;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>Base class for data storage implementation tests.</summary>
[PublicAPI]
public abstract partial class DataStorageTestsBase : TestBase
{
    /// <summary>
    /// The lease a test grants when it needs one that has already expired: a grant rejects a duration that is not
    /// positive, so the test grants this one and then waits several times its length.
    /// </summary>
    private static readonly TimeSpan _ShortLease = TimeSpan.FromMilliseconds(20);

    /// <summary>Gets the data storage instance for testing.</summary>
    protected abstract IDataStorage GetStorage();

    /// <summary>Gets the storage's table-name resolver for testing.</summary>
    protected abstract IStorageTableNames GetTableNames();

    /// <summary>
    /// Applies the storage schema again. The fixture applies it once before the tests; the in-memory storage has no
    /// schema, so the default does nothing.
    /// </summary>
    protected virtual Task ApplySchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Gets the serializer for creating message content.</summary>
    protected abstract IMessageSerializer GetSerializer();

    /// <summary>Gets the data storage capabilities for conditional test execution.</summary>
    protected virtual DataStorageCapabilities Capabilities => DataStorageCapabilities.Default;

    /// <summary>
    /// Gets the <see cref="TimeProvider"/> used by the storage under test. Defaults to
    /// <see cref="TimeProvider.System"/>; providers that want clock-controlled coverage of
    /// time-sensitive predicates override this with a <c>FakeTimeProvider</c> and rebuild their
    /// storage on top of it. SQL providers that depend on database-side time functions (e.g.,
    /// PostgreSQL's <c>now()</c> in the pickup query) skip the controllable-clock parity tests.
    /// </summary>
    protected virtual TimeProvider TimeProvider => TimeProvider.System;

    /// <summary>
    /// Indicates whether <see cref="TimeProvider"/> can be advanced under test. Providers backed
    /// by a <c>FakeTimeProvider</c> return <see langword="true"/>; default <see cref="TimeProvider.System"/>
    /// providers return <see langword="false"/> and the clock-controlled tests are skipped.
    /// </summary>
    protected virtual bool SupportsControllableClock => false;

    /// <summary>
    /// Creates another storage instance with the supplied application clock when the provider supports
    /// relational clock-skew conformance testing. Other providers return <see langword="null"/>.
    /// </summary>
    protected virtual IDataStorage? CreateStorageWithTimeProvider(TimeProvider timeProvider)
    {
        return null;
    }

    /// <summary>
    /// Creates a storage instance with a small retry batch for lane-isolation conformance tests.
    /// </summary>
    protected virtual IDataStorage? CreateStorageWithRetryBatchSize(int retryBatchSize)
    {
        return null;
    }

    /// <summary>Overrides the dispatch timeout when the provider exposes mutable test options.</summary>
    protected virtual bool TrySetDispatchTimeout(TimeSpan dispatchTimeout)
    {
        return false;
    }

    /// <summary>
    /// Gets the host port the database container publishes, so a test can put a Toxiproxy route in front of it, or
    /// <see langword="null"/> for a store with no network connection.
    /// </summary>
    protected virtual int? DatabaseHostPort => null;

    /// <summary>
    /// Creates another storage over the same database that connects through <paramref name="host"/> and
    /// <paramref name="port"/> instead of directly. Called only when <see cref="DatabaseHostPort"/> is set.
    /// </summary>
    protected virtual IDataStorage CreateStorageThrough(string host, int port)
    {
        throw new NotSupportedException("This storage has no network connection to route through a proxy.");
    }

    /// <summary>
    /// Gets whether the storage under test was registered from an EF Core context (<c>UsePostgreSqlEntityFramework</c>,
    /// <c>UseSqlServerEntityFramework</c>) rather than from its own connection settings.
    /// </summary>
    protected virtual bool RegisteredFromEntityFrameworkContext => false;

    /// <summary>Reads the provider's current database UTC time for relational clock conformance.</summary>
    protected virtual Task<DateTime?> GetDatabaseUtcNowAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<DateTime?>(null);
    }

    /// <summary>Reads the persisted lease identity without going through the storage snapshot mapper.</summary>
    protected virtual Task<PersistedLeaseIdentity?> GetPersistedLeaseIdentityAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        return Task.FromResult<PersistedLeaseIdentity?>(null);
    }

    /// <summary>
    /// Persisted lease columns returned by provider-specific test queries. <paramref name="LeaseState" /> is the raw
    /// <see cref="RowLeaseState" /> value, as the column stores it.
    /// </summary>
    protected readonly record struct PersistedLeaseIdentity(
        long LeaseGeneration,
        short LeaseState,
        DateTimeOffset? LeaseExpiresAt,
        string? LeaseHolder
    );

    /// <summary>
    /// Seeds one eligible retry row with an unsupported raw lane value through the provider's
    /// authoritative storage representation, carrying <paramref name="correlationId"/> when one is given. Providers
    /// without a raw-row seam return <see langword="null"/>.
    /// </summary>
    protected virtual Task<Guid?> SeedUnsupportedLaneRetryRowAsync(
        IDataStorage storage,
        bool published,
        short rawLane,
        DateTimeOffset nextRetryAt,
        CancellationToken cancellationToken,
        string? correlationId = null
    )
    {
        return Task.FromResult<Guid?>(null);
    }

    /// <summary>Reads an unsupported-lane retry row without passing its raw value through enum validation.</summary>
    protected virtual Task<PersistedPoisonRetryState?> GetPersistedPoisonRetryStateAsync(
        IDataStorage storage,
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        return Task.FromResult<PersistedPoisonRetryState?>(null);
    }

    /// <summary>Provider-neutral persisted state used to verify poison rows remain unchanged.</summary>
    protected readonly record struct PersistedPoisonRetryState(
        short RawLane,
        string StatusName,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? NextRetryAt,
        long LeaseGeneration,
        short LeaseState,
        DateTimeOffset? LeaseExpiresAt,
        string? LeaseHolder,
        string? ExceptionInfo
    );

    /// <summary>Corrupts an inbox envelope and makes its persisted lease eligible for recovery.</summary>
    protected virtual Task PreparePoisonInboxRecoveryAsync(Guid storageId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Provider does not deserialize persisted inbox envelopes.");

    /// <summary>Reads terminal retention and attempt identity directly from the database.</summary>
    protected virtual Task<PersistedInboxPoisonState> ReadInboxPoisonStateAsync(
        Guid storageId,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException("Provider does not expose relational inbox state.");

    /// <summary>Advances only the fixture row's terminal expiry after its retention interval has been verified.</summary>
    protected virtual Task ExpirePoisonInboxAsync(Guid storageId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Provider does not expose relational inbox expiry.");

    protected readonly record struct PersistedInboxPoisonState(
        DateTimeOffset DatabaseNow,
        string StatusName,
        DateTimeOffset? TerminalAt,
        DateTimeOffset? EffectiveExpiresAt,
        Guid? AttemptId,
        DateTimeOffset? NextRetryAt,
        short LeaseState,
        string Content
    );

    /// <summary>Controllable membership used by storage-provider conformance tests to stamp the owner identity.</summary>
    protected ControlledNodeMembership NodeMembership { get; } = new();

    /// <summary>
    /// Counts persisted received-message rows matching the supplied <paramref name="messageId"/> and
    /// <paramref name="consumerIdentity"/>. Provider-specific because the row visibility after a concurrent upsert
    /// storm needs a direct count query — the public monitoring API does not filter by MessageId.
    /// </summary>
    protected abstract Task<int> CountReceivedMessagesByIdentityAsync(
        string messageId,
        string consumerIdentity,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Thread-safe counter for generating unique logical message IDs.
    /// </summary>
    private static long _messageIdCounter;

    /// <summary>Creates a valid message for testing.</summary>
    protected static Message CreateMessage(string? messageId = null, string? messageName = null, object? value = null)
    {
        var id = messageId ?? $"msg-{Interlocked.Increment(ref _messageIdCounter)}";

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { MessagingHeaders.MessageId, id },
            { MessagingHeaders.MessageName, messageName ?? "TestMessage" },
            { MessagingHeaders.SentTime, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) },
        };

        return new Message(headers, value ?? new { Data = "test" });
    }

    [Fact]
    public virtual async Task should_initialize_schema()
    {
        // when: the fixture already applied the schema, so this pass must find every step recorded
        var act = async () => await ApplySchemaAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public virtual Task should_get_table_names()
    {
        // given
        var tableNames = GetTableNames();

        // when
        var publishedTable = tableNames.GetPublishedTableName();
        var receivedTable = tableNames.GetReceivedTableName();

        // then
        publishedTable.Should().NotBeNullOrEmpty();
        receivedTable.Should().NotBeNullOrEmpty();

        return Task.CompletedTask;
    }

    [Fact]
    public virtual async Task should_converge_inbox_admission_and_require_exact_fence()
    {
        var storage = GetStorage();
        var origin = CreateMessage($"inbox-{Guid.NewGuid():N}", "orders.created");

        ValueTask<InboxAdmissionResult> admit() =>
            storage.AdmitReceivedMessageAsync(
                "orders.created",
                "orders.consumer",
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

        var first = await admit();
        var duplicate = await admit();

        first.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        duplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        duplicate.Message.StorageId.Should().Be(first.Message.StorageId);
        first.Message.InboxGeneration.Should().NotBeNull();

        var originalAttempts = first.Message.InlineAttempts;
        first.Message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                first.Message,
                TimeSpan.FromMinutes(1),
                originalAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        first.Message.InboxAttemptFence.Should().NotBeNull();

        var stale = new MediumMessage
        {
            StorageId = first.Message.StorageId,
            Origin = first.Message.Origin,
            Content = first.Message.Content,
            Lane = first.Message.Lane,
            InboxKey = first.Message.InboxKey,
            InboxGeneration = first.Message.InboxGeneration,
            InboxAttemptFence = first.Message.InboxAttemptFence! with { AttemptId = Guid.NewGuid() },
        };

        (await storage.ConfirmReceivedInboxRoutableAsync(stale, AbortToken))
            .Should()
            .BeFalse("a stale attempt fence must not authorize dispatch");
        (await storage.DeferReceivedInboxOrphanAsync(stale, AbortToken))
            .Should()
            .BeFalse("a stale attempt fence must not release the live claim");
        (await storage.ConfirmReceivedInboxRoutableAsync(first.Message, AbortToken)).Should().BeTrue();
        (await storage.ConfirmReceivedInboxRoutableAsync(first.Message, AbortToken))
            .Should()
            .BeTrue("confirming an already routable generation under its live fence is idempotent");
        first.Message.Lease.State.Should().Be(RowLeaseState.Active, "confirmation keeps the execution claim");

        var releaseStorage = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        var exactIdentity = new MessageLeaseIdentity(
            first.Message.StorageId,
            first.Message.Lease.Generation,
            first.Message.Lane,
            first.Message.InboxAttemptFence
        );
        (await releaseStorage.ReleaseReceivedLeaseAsync(exactIdentity with { InboxAttemptFence = null }, AbortToken))
            .Should()
            .BeFalse("an inbox lease cannot be released without its complete attempt fence");
        (
            await releaseStorage.ReleaseReceivedLeaseAsync(
                exactIdentity with
                {
                    InboxAttemptFence = exactIdentity.InboxAttemptFence! with { AttemptId = Guid.NewGuid() },
                },
                AbortToken
            )
        )
            .Should()
            .BeFalse("a stale attempt cannot release its successor");
        (await releaseStorage.ReleaseReceivedLeaseAsync(exactIdentity, AbortToken)).Should().BeTrue();

        var previousAttempts = first.Message.InlineAttempts;
        first.Message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                first.Message,
                TimeSpan.FromMinutes(1),
                previousAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        var deferredIdentity = new MessageLeaseIdentity(
            first.Message.StorageId,
            first.Message.Lease.Generation,
            first.Message.Lane,
            first.Message.InboxAttemptFence
        );
        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(
                    deferredIdentity with
                    {
                        InboxAttemptFence = deferredIdentity.InboxAttemptFence! with { AttemptId = Guid.NewGuid() },
                    },
                    TimeSpan.FromMinutes(5)
                ),
                AbortToken
            )
        )
            .Should()
            .BeFalse("a stale attempt cannot defer its successor");
        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(deferredIdentity, TimeSpan.FromMinutes(5)),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Guarantee("MSG-INBOX-01")]
    [Fact]
    public virtual async Task should_converge_n_way_inbox_admission_on_one_generation()
    {
        var storage = GetStorage();
        var origin = CreateMessage($"inbox-race-{Guid.NewGuid():N}", "orders.created");

        var admissions = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => _AdmitInboxAsync(storage, origin).AsTask())
        );

        admissions.Should().ContainSingle(result => result.Disposition == InboxAdmissionDisposition.Winner);
        admissions
            .Where(result => result.Disposition != InboxAdmissionDisposition.Winner)
            .Should()
            .OnlyContain(result => result.Disposition == InboxAdmissionDisposition.InFlightDuplicate);
        admissions.Select(result => result.Message.StorageId).Distinct().Should().ContainSingle();
        admissions.Select(result => result.Message.InboxGeneration).Distinct().Should().ContainSingle();
    }

    [Guarantee("MSG-INBOX-01")]
    [Fact]
    public virtual async Task should_admit_exactly_one_of_many_admissions_of_one_key_released_together()
    {
        // given — every admission waits on one gate, so they reach the database as close together as the pool allows
        const int admissionCount = 32;
        var storage = GetStorage();
        var messageId = $"inbox-barrier-{Guid.NewGuid():N}";
        var origin = CreateMessage(messageId, "orders.created");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Enumerable
            .Range(0, admissionCount)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        await gate.Task.Bounded();
                        return await _AdmitInboxAsync(storage, origin);
                    },
                    AbortToken
                )
            )
            .ToList();

        // when
        gate.SetResult();
        var admissions = await Task.WhenAll(pending);

        // then — one winner, every other admission reports the duplicate, and the key holds one row
        admissions.Should().ContainSingle(result => result.Disposition == InboxAdmissionDisposition.Winner);
        admissions
            .Where(result => result.Disposition != InboxAdmissionDisposition.Winner)
            .Should()
            .HaveCount(admissionCount - 1)
            .And.OnlyContain(result => result.Disposition == InboxAdmissionDisposition.InFlightDuplicate);
        admissions.Select(result => result.Message.StorageId).Distinct().Should().ContainSingle();
        (await CountReceivedMessagesByIdentityAsync(messageId, "orders.consumer-a", AbortToken)).Should().Be(1);
    }

    [Guarantee("MSG-INBOX-03")]
    [Fact]
    public virtual async Task should_isolate_every_persisted_inbox_key_component()
    {
        var storage = GetStorage();
        var messageId = $"inbox-isolation-{Guid.NewGuid():N}";

        static Message WithTenant(Message message, string? tenantId)
        {
            if (tenantId is null)
            {
                message.Headers.Remove(Headers.TenantId);
            }
            else
            {
                message.Headers[Headers.TenantId] = tenantId;
            }

            return message;
        }

        var first = await _AdmitInboxAsync(storage, WithTenant(CreateMessage(messageId, "orders.created"), null));
        var tenantA = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), "tenant-a")
        );
        var tenantB = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), "tenant-b")
        );
        var queue = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), null),
            lane: MessageLane.Queue
        );
        var contractV2 = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), null),
            contractVersion: "v2"
        );
        var consumerB = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), null),
            consumerIdentity: "orders.consumer-b"
        );
        var generationOne = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), null),
            generation: 1
        );
        var contractCase = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "Orders.Created"), null)
        );
        var contractTrailingSpace = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created "), null)
        );
        var contractComposedUnicode = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.créated"), null)
        );
        var contractDecomposedUnicode = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.cre\u0301ated"), null)
        );
        var tenantlessDuplicate = await _AdmitInboxAsync(
            storage,
            WithTenant(CreateMessage(messageId, "orders.created"), "   ")
        );

        new[]
        {
            first,
            tenantA,
            tenantB,
            queue,
            contractV2,
            consumerB,
            generationOne,
            contractCase,
            contractTrailingSpace,
            contractComposedUnicode,
            contractDecomposedUnicode,
        }
            .Should()
            .OnlyContain(result => result.Disposition == InboxAdmissionDisposition.Winner);
        tenantlessDuplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
    }

    [Guarantee("MSG-INBOX-03")]
    [Fact]
    public virtual async Task should_enforce_inbox_key_length_boundaries_without_truncation()
    {
        var storage = GetStorage();
        var maximum = CreateMessage(new string('m', 200), new string('n', 200));
        maximum.Headers[Headers.TenantId] = new string('t', 200);

        (
            await _AdmitInboxAsync(
                storage,
                maximum,
                consumerIdentity: new string('c', 200),
                contractVersion: new string('v', 100)
            )
        )
            .Disposition.Should()
            .Be(InboxAdmissionDisposition.Winner);

        Func<Task> oversizedName = async () =>
            await _AdmitInboxAsync(storage, CreateMessage($"name-{Guid.NewGuid():N}", new string('n', 201)));
        Func<Task> oversizedConsumer = async () =>
            await _AdmitInboxAsync(
                storage,
                CreateMessage($"consumer-{Guid.NewGuid():N}", "orders.created"),
                consumerIdentity: new string('c', 201)
            );
        Func<Task> oversizedVersion = async () =>
            await _AdmitInboxAsync(
                storage,
                CreateMessage($"version-{Guid.NewGuid():N}", "orders.created"),
                contractVersion: new string('v', 101)
            );
        Func<Task> oversizedMessageId = async () =>
            await _AdmitInboxAsync(storage, CreateMessage(new string('m', 201), "orders.created"));
        var oversizedTenant = CreateMessage($"tenant-{Guid.NewGuid():N}", "orders.created");
        oversizedTenant.Headers[Headers.TenantId] = new string('t', 201);
        Func<Task> oversizedTenantAct = async () => await _AdmitInboxAsync(storage, oversizedTenant);

        await oversizedName.Should().ThrowAsync<ArgumentException>();
        await oversizedConsumer.Should().ThrowAsync<ArgumentException>();
        await oversizedVersion.Should().ThrowAsync<ArgumentException>();
        await oversizedMessageId.Should().ThrowAsync<ArgumentException>();
        await oversizedTenantAct.Should().ThrowAsync<ArgumentException>();
    }

    [Guarantee("MSG-INBOX-02")]
    [Fact]
    public virtual async Task should_suppress_terminal_inbox_redelivery()
    {
        var storage = GetStorage();
        var origin = CreateMessage($"inbox-terminal-{Guid.NewGuid():N}", "orders.created");
        var admitted = await _AdmitInboxAsync(storage, origin);

        admitted.Message.InlineAttempts++;
        (
            await storage.LeaseReceiveAndReserveAttemptAsync(
                admitted.Message,
                TimeSpan.FromMinutes(1),
                originalInlineAttempts: 0,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
        (
            await storage.ChangeReceiveRetryStateAsync(
                admitted.Message,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 1,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        var redelivery = await _AdmitInboxAsync(storage, origin);

        redelivery.Disposition.Should().Be(InboxAdmissionDisposition.TerminalFailedDuplicate);
        redelivery.Message.StorageId.Should().Be(admitted.Message.StorageId);
    }

    [Guarantee("MSG-DASH-01")]
    [Fact]
    public virtual async Task should_apply_audited_inbox_operations_once_and_reject_operation_identity_reuse()
    {
        var storage = GetStorage();
        var admitted = await _AdmitInboxAsync(
            storage,
            CreateMessage($"inbox-operations-{Guid.NewGuid():N}", "orders.created")
        );
        admitted.Message.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(admitted.Message, TimeSpan.FromMinutes(1), 0, AbortToken))
            .Should()
            .BeTrue();
        // The terminal shape a consumer's fail rule (or spent budget) leaves behind after three delayed retries.
        admitted.Message.Retries = 3;
        (
            await storage.ChangeReceiveRetryStateAsync(
                admitted.Message,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                null,
                keepLease: false,
                0,
                1,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator-a")], authenticationType: "test")
        );
        var authorization = new OperatorAuthorizationContext(principal);
        var operationId = Guid.NewGuid();
        var incarnation = admitted.Message.InboxGeneration!.IncarnationId;
        var request = new InboxOperationRequest(
            operationId,
            incarnation,
            StatusName.Failed,
            "retry after repair",
            authorization
        );
        var operations = storage.GetInboxOperationsApi();

        var attempts = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => operations.ForceReprocessAsync(request, AbortToken).AsTask())
        );
        var first = attempts.Should().ContainSingle(result => !result.IsReplay).Which;
        attempts.Should().OnlyContain(result => result.Outcome == InboxOperationOutcome.Applied);
        attempts.Select(result => result.ChildIncarnationId).Distinct().Should().ContainSingle();
        var replay = await operations.ForceReprocessAsync(request, AbortToken);
        var conflict = await operations.ForceReprocessAsync(
            request with
            {
                ExpectedStatus = StatusName.Succeeded,
            },
            AbortToken
        );

        first.Outcome.Should().Be(InboxOperationOutcome.Applied);
        first.ChildGeneration.Should().Be(admitted.Message.InboxGeneration.Number + 1);
        replay.IsReplay.Should().BeTrue();
        replay.ChildIncarnationId.Should().Be(first.ChildIncarnationId);
        conflict.Outcome.Should().Be(InboxOperationOutcome.OperationConflict);

        var page = await operations.QueryAsync(
            new InboxGenerationQuery { IncarnationId = first.ChildIncarnationId },
            authorization,
            AbortToken
        );
        page.Items.Should().ContainSingle();
        page.Items[0].ReplayParentIncarnationId.Should().Be(incarnation);
        page.Items[0].ReplayOperationId.Should().Be(operationId);

        // The re-executed generation starts over with its consumer's full failure-policy budget.
        var child = await storage.GetMonitoringApi().GetReceivedMessageAsync(first.ChildStorageId!.Value, AbortToken);
        child.Should().NotBeNull();
        child!.Retries.Should().Be(0);
        child.InlineAttempts.Should().Be(0);
        child.NextRetryAt.Should().NotBeNull("the child is due for a fresh dispatch");
    }

    public virtual async Task should_expire_terminal_poison_inbox_and_allow_readmission(MessageLane lane)
    {
        var storage = GetStorage();
        var origin = CreateMessage($"inbox-poison-retention-{Guid.NewGuid():N}", "orders.created");
        var retention = TimeSpan.FromMinutes(17);
        var admitted = await storage.AdmitReceivedMessageAsync(
            origin.Name,
            "orders.consumer-a",
            "v1",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = lane,
            },
            inboxRetention: retention,
            cancellationToken: AbortToken
        );
        admitted.Message.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(admitted.Message, TimeSpan.FromMinutes(1), 0, AbortToken))
            .Should()
            .BeTrue();
        await PreparePoisonInboxRecoveryAsync(admitted.Message.StorageId, AbortToken);
        var before = await ReadInboxPoisonStateAsync(admitted.Message.StorageId, AbortToken);
        before.AttemptId.Should().NotBeNull();
        Func<Task> nonterminalRedelivery = async () => await _AdmitInboxAsync(storage, origin, lane: lane);
        await nonterminalRedelivery.Should().ThrowAsync<JsonException>();

        var picked = await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken);
        picked.Should().NotContain(message => message.StorageId == admitted.Message.StorageId);
        var terminal = await ReadInboxPoisonStateAsync(admitted.Message.StorageId, AbortToken);
        terminal.StatusName.Should().Be(nameof(StatusName.Failed));
        terminal.TerminalAt.Should().NotBeNull();
        terminal.TerminalAt!.Value.Should().BeOnOrAfter(before.DatabaseNow).And.BeOnOrBefore(terminal.DatabaseNow);
        terminal.EffectiveExpiresAt.Should().Be(terminal.TerminalAt.Value.Add(retention));
        terminal.AttemptId.Should().BeNull();
        terminal.NextRetryAt.Should().BeNull();
        terminal.LeaseState.Should().NotBe((short)RowLeaseState.Active);
        terminal.Content.Should().Be("not-json");

        var duplicate = await _AdmitInboxAsync(storage, origin, lane: lane);
        duplicate.Disposition.Should().Be(InboxAdmissionDisposition.TerminalFailedDuplicate);
        duplicate.ShouldDispatch.Should().BeFalse();
        duplicate.Message.StorageId.Should().Be(admitted.Message.StorageId);
        duplicate.Message.Content.Should().Be("not-json");
        await storage.DeleteExpiresAsync(
            GetTableNames().GetReceivedTableName(),
            DateTimeOffset.UtcNow,
            cancellationToken: AbortToken
        );
        (await ReadInboxPoisonStateAsync(admitted.Message.StorageId, AbortToken)).Content.Should().Be("not-json");

        await ExpirePoisonInboxAsync(admitted.Message.StorageId, AbortToken);
        await storage.DeleteExpiresAsync(
            GetTableNames().GetReceivedTableName(),
            DateTimeOffset.UtcNow,
            cancellationToken: AbortToken
        );
        var readmitted = await _AdmitInboxAsync(storage, origin, lane: lane);
        readmitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        readmitted
            .Message.InboxGeneration!.IncarnationId.Should()
            .NotBe(admitted.Message.InboxGeneration!.IncarnationId);
        readmitted.Message.StorageId.Should().NotBe(admitted.Message.StorageId);
    }

    [Theory]
    [InlineData(MessageLane.Bus, 0L)]
    [InlineData(MessageLane.Queue, 7L)]
    public virtual async Task should_isolate_replay_lifecycles_after_root_purge(MessageLane lane, long rootGeneration)
    {
        var storage = GetStorage();
        var operations = storage.GetInboxOperationsApi();
        var origin = CreateMessage($"inbox-lifecycles-{Guid.NewGuid():N}", "orders.created");
        var authorization = new OperatorAuthorizationContext(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "lifecycle-operator")], "test"))
        );
        var firstRoot = await _AdmitInboxAsync(storage, origin, lane: lane, generation: rootGeneration);
        await _CompleteInboxForReplayAsync(storage, firstRoot.Message);
        var firstRequest = new InboxOperationRequest(
            Guid.NewGuid(),
            firstRoot.Message.InboxGeneration!.IncarnationId,
            StatusName.Failed,
            "reprocess first lifecycle",
            authorization
        );
        var firstChild = await operations.ForceReprocessAsync(firstRequest, AbortToken);
        firstChild.Outcome.Should().Be(InboxOperationOutcome.Applied);
        var childMessage = new MediumMessage
        {
            StorageId = firstChild.ChildStorageId!.Value,
            Origin = origin,
            Content = firstRoot.Message.Content,
            Lane = lane,
            InboxKey = firstRoot.Message.InboxKey! with { Generation = firstChild.ChildGeneration!.Value },
            InboxGeneration = new InboxGeneration(
                firstChild.ChildGeneration.Value,
                firstChild.ChildIncarnationId!.Value
            ),
        };
        await _CompleteInboxForReplayAsync(storage, childMessage);
        var childRequest = firstRequest with
        {
            OperationId = Guid.NewGuid(),
            ExpectedIncarnationId = firstChild.ChildIncarnationId.Value,
            Reason = "retain old replay evidence",
        };
        (await operations.HoldAsync(childRequest, AbortToken)).Outcome.Should().Be(InboxOperationOutcome.Applied);
        (await operations.PurgeAsync(firstRequest with { OperationId = Guid.NewGuid() }, AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);

        var secondRoot = await _AdmitInboxAsync(storage, origin, lane: lane, generation: rootGeneration);
        secondRoot.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        secondRoot.Message.InboxGeneration!.Number.Should().Be(rootGeneration);
        secondRoot
            .Message.InboxGeneration.IncarnationId.Should()
            .NotBe(firstRoot.Message.InboxGeneration.IncarnationId);
        await _CompleteInboxForReplayAsync(storage, secondRoot.Message);
        var secondRequest = firstRequest with
        {
            OperationId = Guid.NewGuid(),
            ExpectedIncarnationId = secondRoot.Message.InboxGeneration.IncarnationId,
        };
        var secondChild = await operations.ForceReprocessAsync(secondRequest, AbortToken);
        secondChild.Outcome.Should().Be(InboxOperationOutcome.Applied);
        secondChild.ChildGeneration.Should().Be(firstChild.ChildGeneration);
        secondChild.ChildIncarnationId.Should().NotBe(firstChild.ChildIncarnationId!.Value);

        var oldView = await operations.QueryAsync(
            new InboxGenerationQuery { IncarnationId = firstChild.ChildIncarnationId },
            authorization,
            AbortToken
        );
        oldView.Items.Should().ContainSingle();
        oldView.Items[0].IsHeld.Should().BeTrue();
        oldView.Items[0].ReplayParentIncarnationId.Should().Be(firstRequest.ExpectedIncarnationId);
        var newView = await operations.QueryAsync(
            new InboxGenerationQuery { IncarnationId = secondChild.ChildIncarnationId },
            authorization,
            AbortToken
        );
        newView.Items.Should().ContainSingle();
        newView.Items[0].ReplayParentIncarnationId.Should().Be(secondRequest.ExpectedIncarnationId);
        newView.Items[0].IsCurrentGeneration.Should().BeTrue();

        // Receipts outlive the parent row and must still identify the original replay child.
        var oldReceipt = await operations.ForceReprocessAsync(firstRequest, AbortToken);
        oldReceipt.IsReplay.Should().BeTrue();
        oldReceipt.ChildIncarnationId.Should().Be(firstChild.ChildIncarnationId);
        var duplicate = await _AdmitInboxAsync(storage, origin, lane: lane, generation: rootGeneration);
        duplicate.Disposition.Should().Be(InboxAdmissionDisposition.TerminalFailedDuplicate);
        duplicate.Message.StorageId.Should().Be(secondRoot.Message.StorageId);

        // Explicit admission generations remain independent of replay generations with the same number.
        var explicitRoot = await _AdmitInboxAsync(storage, origin, lane: lane, generation: rootGeneration + 1);
        explicitRoot.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        explicitRoot.Message.StorageId.Should().NotBe(firstChild.ChildStorageId!.Value);
        explicitRoot.Message.StorageId.Should().NotBe(secondChild.ChildStorageId!.Value);
        (await operations.ReleaseHoldAsync(childRequest with { OperationId = Guid.NewGuid() }, AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        (await operations.PurgeAsync(childRequest with { OperationId = Guid.NewGuid() }, AbortToken))
            .Outcome.Should()
            .Be(InboxOperationOutcome.Applied);
        var explicitDuplicate = await _AdmitInboxAsync(storage, origin, lane: lane, generation: rootGeneration + 1);
        explicitDuplicate.Disposition.Should().Be(InboxAdmissionDisposition.InFlightDuplicate);
        explicitDuplicate.Message.StorageId.Should().Be(explicitRoot.Message.StorageId);
        (await operations.ForceReprocessAsync(firstRequest, AbortToken))
            .ChildIncarnationId.Should()
            .Be(firstChild.ChildIncarnationId);
    }

    private static async Task _CompleteInboxForReplayAsync(IDataStorage storage, MediumMessage message)
    {
        message.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(message, TimeSpan.FromMinutes(1), 0, AbortToken))
            .Should()
            .BeTrue();
        (
            await storage.ChangeReceiveRetryStateAsync(
                message,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                null,
                keepLease: false,
                0,
                1,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    private static ValueTask<InboxAdmissionResult> _AdmitInboxAsync(
        IDataStorage storage,
        Message origin,
        string consumerIdentity = "orders.consumer-a",
        string contractVersion = "v1",
        MessageLane lane = MessageLane.Bus,
        long generation = 0
    )
    {
        return storage.AdmitReceivedMessageAsync(
            origin.Name,
            consumerIdentity,
            contractVersion,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = lane,
            },
            generation,
            cancellationToken: AbortToken
        );
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "order-42")]
    [InlineData(true, null)]
    [InlineData(true, "order-42")]
    public async Task should_round_trip_routing_affinity_through_storage_and_retry(bool received, string? key)
    {
        var storage = GetStorage();
        var origin = CreateMessage();
        if (key is not null)
        {
            origin.Headers[MessagingHeaders.RoutingAffinityKey] = key;
        }

        var stored = received
            ? await storage.StoreReceivedMessageAsync("affinity", "affinity-group", origin, AbortToken)
            : await storage.StoreMessageAsync("affinity", origin, cancellationToken: AbortToken);
        stored.Origin.Headers["retry-probe"] = "preserved";
        if (received)
        {
            await storage.ChangeReceiveStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            );
        }
        else
        {
            await storage.ChangePublishStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            );
        }

        var reloaded = received
            ? await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken)
            : await storage.GetMonitoringApi().GetPublishedMessageAsync(stored.StorageId, AbortToken);
        reloaded.Should().NotBeNull();
        reloaded!.RoutingAffinityKey.Should().Be(key);
        var fromContent = GetSerializer().Deserialize(reloaded.Content)!;
        fromContent.Headers.TryGetValue(MessagingHeaders.RoutingAffinityKey, out var restoredKey);
        restoredKey.Should().Be(key);
        fromContent.Headers["retry-probe"].Should().Be("preserved");
    }

    [Fact]
    public virtual async Task should_store_published_message()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        const string messageName = "test-published-message";

        // when
        var result = await storage.StoreMessageAsync(messageName, message, cancellationToken: AbortToken);

        // then
        result.Should().NotBeNull();
        result.StorageId.Should().NotBe(Guid.Empty);
        result.Origin.Should().BeSameAs(message);
    }

    [Guarantee("MSG-PUB-02")]
    [Fact]
    public virtual async Task should_store_scheduled_message_with_atomic_not_before_state()
    {
        if (!Capabilities.SupportsDelayedScheduling || !Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not support delayed scheduling and monitoring roundtrip");
        }

        var storage = GetStorage();
        var publishAt = TimeProvider.GetUtcNow().AddMinutes(30);
        var envelope = new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = CreateMessage(),
            Content = string.Empty,
            Lane = MessageLane.Bus,
        };

        var stored = await storage.StoreScheduledMessageAsync(
            "scheduled-atomic-state",
            envelope,
            publishAt,
            cancellationToken: AbortToken
        );

        stored.ExpiresAt.Should().BeCloseTo(publishAt, TimeSpan.FromMilliseconds(1));
        stored.NextRetryAt.Should().BeNull();

        var roundTripped = await storage.GetMonitoringApi().GetPublishedMessageAsync(stored.StorageId, AbortToken);
        roundTripped.Should().NotBeNull();
        roundTripped!.ExpiresAt.Should().BeCloseTo(publishAt, TimeSpan.FromSeconds(1));
        roundTripped.NextRetryAt.Should().BeNull();

        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "scheduled-atomic-state",
                    PageSize = 20,
                },
                AbortToken
            );
        page.Items.Should().ContainSingle().Which.StatusName.Should().Be(StatusName.Delayed);
    }

    [Fact]
    public virtual async Task should_store_published_message_with_non_numeric_message_id()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage("non-numeric-id");

        // when
        var result = await storage.StoreMessageAsync("test-published-message", message, cancellationToken: AbortToken);

        // then
        result.Should().NotBeNull();
        result.StorageId.Should().NotBe(Guid.Empty);
        result.Origin.Id.Should().Be("non-numeric-id");
    }

    [Fact]
    public virtual async Task should_store_published_message_with_intent_type()
    {
        // given
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not support monitoring roundtrip");
        }

        var storage = GetStorage();
        var legacyIntents = new[] { (MessageLane.Bus, Value: (short)0), (MessageLane.Queue, Value: (short)1) };

        foreach (var (lane, value) in legacyIntents)
        {
            var envelope = new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = lane,
            };

            // when
            var result = await storage.StoreMessageAsync(
                $"test-published-message-{lane}",
                envelope,
                cancellationToken: AbortToken
            );

            // then
            result.Lane.Should().Be(lane);
            ((short)result.Lane).Should().Be(value);
            var roundTripped = await storage.GetMonitoringApi().GetPublishedMessageAsync(result.StorageId, AbortToken);
            roundTripped.Should().NotBeNull();
            roundTripped!.Lane.Should().Be(lane);
            ((short)roundTripped.Lane).Should().Be(value);
        }
    }

    [Fact]
    public virtual async Task should_filter_monitoring_messages_by_intent_type()
    {
        // given
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not support monitoring roundtrip");
        }

        var storage = GetStorage();
        await storage.StoreMessageAsync(
            "intent-filter",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken: AbortToken
        );
        await storage.StoreMessageAsync(
            "intent-filter",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Queue,
            },
            cancellationToken: AbortToken
        );

        // when
        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = "intent-filter",
                    Lane = MessageLane.Queue,
                    PageSize = 20,
                },
                AbortToken
            );

        // then
        page.Items.Should().OnlyContain(message => message.Lane == MessageLane.Queue);
        page.Items.Should().ContainSingle();
    }

    [Fact]
    public virtual async Task should_store_received_message()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        const string messageName = "test-received-message";
        const string consumerIdentity = "test-group";

        // when
        var result = await storage.StoreReceivedMessageAsync(messageName, consumerIdentity, message, AbortToken);

        // then
        result.Should().NotBeNull();
        result.StorageId.Should().NotBe(Guid.Empty);
        result.Origin.Should().BeSameAs(message);
    }

    [Fact]
    public virtual async Task should_store_received_bus_and_queue_rows_with_same_identity()
    {
        // given
        var storage = GetStorage();
        var messageId = $"same-identity-{Guid.NewGuid():N}";
        var bus = CreateMessage(messageId);
        var queue = CreateMessage(messageId);
        const string messageName = "test-received-message";
        const string consumerIdentity = "test-group";

        // when
        await storage.StoreReceivedMessageAsync(
            messageName,
            consumerIdentity,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = bus,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            AbortToken
        );
        await storage.StoreReceivedMessageAsync(
            messageName,
            consumerIdentity,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = queue,
                Content = string.Empty,
                Lane = MessageLane.Queue,
            },
            AbortToken
        );

        // then
        var rowCount = await CountReceivedMessagesByIdentityAsync(messageId, consumerIdentity, AbortToken);
        rowCount.Should().Be(2);
    }

    [Fact]
    public virtual async Task should_filter_received_messages_by_consumer_identity()
    {
        // given — one message delivered to two consumers, plus an unrelated consumer's row under the same name
        var storage = GetStorage();
        var messageName = $"identity-filter-{Guid.NewGuid():N}";
        var shared = CreateMessage($"identity-filter-shared-{Guid.NewGuid():N}", messageName);
        await storage.StoreReceivedMessageAsync(messageName, "billing.invoice-projection", shared, AbortToken);
        await storage.StoreReceivedMessageAsync(messageName, "orders.fulfillment", shared, AbortToken);
        await storage.StoreReceivedMessageAsync(
            messageName,
            "orders.fulfillment",
            CreateMessage(messageName: messageName),
            AbortToken
        );

        // when
        var page = await storage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = messageName,
                    ConsumerIdentity = "billing.invoice-projection",
                    CurrentPage = 0,
                    PageSize = 20,
                },
                AbortToken
            );

        // then
        var row = page.Items.Should().ContainSingle().Subject;
        row.ConsumerIdentity.Should().Be("billing.invoice-projection");
        row.MessageId.Should().Be(shared.Id);
    }

    [Fact]
    public virtual async Task should_store_received_exception_message()
    {
        // given
        var storage = GetStorage();
        var serializer = GetSerializer();
        const string messageName = "exception-message";
        const string consumerIdentity = "test-group";
        // StoreReceivedExceptionMessageAsync expects serialized Message JSON with headers, not raw text
        var message = CreateMessage();
        var content = serializer.Serialize(message);

        // when
        var act = async () =>
            await storage.StoreReceivedExceptionMessageAsync(
                messageName,
                consumerIdentity,
                content,
                cancellationToken: AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public virtual async Task should_change_publish_state()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync("state-test", message, cancellationToken: AbortToken);

        var retryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(5));
        var nextRetryAt = _Now().Add(retryDelay.Delay);

        // when — transition to Failed with a future NextRetryAt so the row stays mutable and the
        // state transition can be read back through the monitoring API.
        var result = await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: retryDelay,
            cancellationToken: AbortToken
        );

        // then — the storage write must succeed and the persisted row must reflect the new state.
        result.Should().BeTrue("the state transition must succeed against a fresh, non-terminal row");

        if (Capabilities.SupportsMonitoringApi)
        {
            var roundTripped = await storage
                .GetMonitoringApi()
                .GetPublishedMessageAsync(storedMessage.StorageId, AbortToken);
            roundTripped.Should().NotBeNull("the row must persist after a successful state change");
            roundTripped!
                .NextRetryAt.Should()
                .NotBeNull("NextRetryAt must be persisted by ChangePublishStateAsync")
                .And.BeCloseTo(nextRetryAt, TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public virtual async Task should_change_receive_state()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreReceivedMessageAsync("state-test", "group", message, AbortToken);

        var retryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(5));
        var nextRetryAt = _Now().Add(retryDelay.Delay);

        // when — transition to Failed with a future NextRetryAt so the row stays mutable and the
        // state transition can be read back through the monitoring API.
        var result = await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: retryDelay,
            cancellationToken: AbortToken
        );

        // then — the storage write must succeed and the persisted row must reflect the new state.
        result.Should().BeTrue("the state transition must succeed against a fresh, non-terminal row");

        if (Capabilities.SupportsMonitoringApi)
        {
            var roundTripped = await storage
                .GetMonitoringApi()
                .GetReceivedMessageAsync(storedMessage.StorageId, AbortToken);
            roundTripped.Should().NotBeNull("the row must persist after a successful state change");
            roundTripped!
                .NextRetryAt.Should()
                .NotBeNull("NextRetryAt must be persisted by ChangeReceiveStateAsync")
                .And.BeCloseTo(nextRetryAt, TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_keep_a_later_due_time_only_when_the_retry_delay_asks_to(bool published)
    {
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not expose the monitoring API needed to read the persisted due time back");
        }

        var storage = GetStorage();
        var message = published
            ? await storage.StoreMessageAsync("retry-delay-later-due", CreateMessage(), cancellationToken: AbortToken)
            : await storage.StoreReceivedMessageAsync(
                "retry-delay-later-due",
                "retry-delay-later-due-group",
                CreateMessage(),
                AbortToken
            );

        async Task<DateTimeOffset> scheduleAsync(RetryDelay retryDelay)
        {
            var changed = published
                ? await storage.ChangePublishStateAsync(
                    message,
                    StatusName.Failed,
                    retryDelay: retryDelay,
                    cancellationToken: AbortToken
                )
                : await storage.ChangeReceiveStateAsync(
                    message,
                    StatusName.Failed,
                    retryDelay: retryDelay,
                    cancellationToken: AbortToken
                );
            changed.Should().BeTrue();
            var persisted = published
                ? await storage.GetMonitoringApi().GetPublishedMessageAsync(message.StorageId, AbortToken)
                : await storage.GetMonitoringApi().GetReceivedMessageAsync(message.StorageId, AbortToken);

            return persisted!.NextRetryAt!.Value;
        }

        var scheduled = await scheduleAsync(RetryDelay.Exactly(TimeSpan.FromHours(1)));

        (await scheduleAsync(RetryDelay.AtLeast(TimeSpan.FromMinutes(1))))
            .Should()
            .Be(scheduled, "AtLeast keeps a due time already later than its own");
        var extended = await scheduleAsync(RetryDelay.AtLeast(TimeSpan.FromHours(2)));
        extended.Should().BeAfter(scheduled, "AtLeast moves an earlier due time out to its own");
        (await scheduleAsync(RetryDelay.Exactly(TimeSpan.FromMinutes(1))))
            .Should()
            .BeBefore(scheduled, "Exactly replaces a later due time");
    }

    [Fact]
    public virtual Task should_preserve_persisted_envelope_when_published_transition_declares_preserve()
    {
        return _ShouldPreservePersistedEnvelopeAsync(received: false);
    }

    [Fact]
    public virtual Task should_preserve_persisted_envelope_when_received_transition_declares_preserve()
    {
        return _ShouldPreservePersistedEnvelopeAsync(received: true);
    }

    [Fact]
    public virtual Task should_refresh_persisted_envelope_when_published_transition_declares_refresh()
    {
        return _ShouldRefreshPersistedEnvelopeAsync(received: false);
    }

    [Fact]
    public virtual Task should_refresh_persisted_envelope_when_received_transition_declares_refresh()
    {
        return _ShouldRefreshPersistedEnvelopeAsync(received: true);
    }

    /// <summary>
    /// <see cref="MessageContentWrite.Preserve"/> promises the stored envelope is left alone. A caller that
    /// mutated its own <c>Origin</c> without asking for a rewrite must therefore see none of that mutation in
    /// the row — the providers that persist serialized bytes get this for free, so this pins the providers
    /// that keep a live envelope to the same contract.
    /// </summary>
    private async Task _ShouldPreservePersistedEnvelopeAsync(bool received)
    {
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not expose the monitoring API needed to read the persisted envelope back");
        }

        // given — a stored row and the exact envelope bytes storage holds for it
        var storage = GetStorage();
        var stored = received
            ? await storage.StoreReceivedMessageAsync(
                "content-preserve",
                "content-preserve-group",
                CreateMessage(),
                AbortToken
            )
            : await storage.StoreMessageAsync("content-preserve", CreateMessage(), cancellationToken: AbortToken);

        var persistedContent = stored.Content;

        // when — the caller stamps its envelope the way the failure paths do, but declares Preserve
        stored.Origin.AddOrUpdateException(new InvalidOperationException("preserve-probe"));
        var retryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(5));
        var nextRetryAt = _Now().Add(retryDelay.Delay);
        var changed = received
            ? await storage.ChangeReceiveStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                retryDelay,
                cancellationToken: AbortToken
            )
            : await storage.ChangePublishStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                retryDelay: retryDelay,
                cancellationToken: AbortToken
            );

        // then — the transition landed, but the unwritten mutation never reached the row
        changed.Should().BeTrue("the transition must succeed against a fresh, non-terminal row");

        var roundTripped = received
            ? await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken)
            : await storage.GetMonitoringApi().GetPublishedMessageAsync(stored.StorageId, AbortToken);

        roundTripped.Should().NotBeNull("the row must persist after a successful state change");
        roundTripped!
            .NextRetryAt.Should()
            .NotBeNull("the state transition must still be persisted")
            .And.BeCloseTo(nextRetryAt, TimeSpan.FromSeconds(1));
        roundTripped.Content.Should().Be(persistedContent, "Preserve must leave the stored envelope byte-identical");
        roundTripped
            .Origin.Headers.Should()
            .NotContainKey(
                MessagingHeaders.Exception,
                "a mutation the caller never asked storage to write must not leak into the row"
            );
    }

    /// <summary>
    /// <see cref="MessageContentWrite.Refresh"/> is what the failure paths use after stamping the exception
    /// onto <c>Origin</c>. It must push that mutation all the way into the row and re-sync the caller's
    /// <c>Content</c>, so the next pickup reads an envelope that agrees with its own bytes.
    /// </summary>
    private async Task _ShouldRefreshPersistedEnvelopeAsync(bool received)
    {
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not expose the monitoring API needed to read the persisted envelope back");
        }

        // given — a stored row and the exact envelope bytes storage holds for it
        var storage = GetStorage();
        var stored = received
            ? await storage.StoreReceivedMessageAsync(
                "content-refresh",
                "content-refresh-group",
                CreateMessage(),
                AbortToken
            )
            : await storage.StoreMessageAsync("content-refresh", CreateMessage(), cancellationToken: AbortToken);

        var persistedContent = stored.Content;

        // when — the caller stamps the exception onto Origin and declares Refresh, as the failure paths do
        stored.Origin.AddOrUpdateException(new InvalidOperationException("refresh-probe"));
        var expectedContent = GetSerializer().Serialize(stored.Origin);
        var retryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(5));
        var nextRetryAt = _Now().Add(retryDelay.Delay);
        var changed = received
            ? await storage.ChangeReceiveStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay,
                cancellationToken: AbortToken
            )
            : await storage.ChangePublishStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay: retryDelay,
                cancellationToken: AbortToken
            );

        // then — the mutated envelope is what storage now holds, on the row and on the caller's copy
        changed.Should().BeTrue("the transition must succeed against a fresh, non-terminal row");
        expectedContent
            .Should()
            .NotBe(persistedContent, "the probe must actually change the envelope, or this test proves nothing");
        stored.Content.Should().Be(expectedContent, "Refresh must re-sync the caller's Content with its Origin");

        var roundTripped = received
            ? await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken)
            : await storage.GetMonitoringApi().GetPublishedMessageAsync(stored.StorageId, AbortToken);

        roundTripped.Should().NotBeNull("the row must persist after a successful state change");
        roundTripped!.Content.Should().Be(expectedContent, "Refresh must persist the mutated envelope");
        roundTripped
            .Origin.Headers.Should()
            .ContainKey(
                MessagingHeaders.Exception,
                "the persisted Origin must agree with the Content that Refresh just wrote"
            )
            .WhoseValue.Should()
            .Be(nameof(InvalidOperationException));
    }

    [Fact]
    public virtual async Task should_change_publish_state_to_delayed()
    {
        // Skip if storage doesn't support delayed scheduling
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync("delayed-test", message, cancellationToken: AbortToken);

        // when
        var act = async () => await storage.ChangePublishStateToDelayedAsync([storedMessage], AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Guarantee("MSG-STORE-01")]
    [Fact]
    public virtual async Task should_not_flip_terminal_published_row_back_to_delayed()
    {
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given — a row sealed terminal (Succeeded, no scheduled retry). The dispatcher's shutdown
        // flush (DisposeAsync → ChangePublishStateToDelayedAsync) can race a consumer that just
        // dispatched the same row; once one side seals it, the flush must not resurrect it as Delayed.
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "terminal-delayed-guard",
            CreateMessage(),
            cancellationToken: AbortToken
        );

        var sealedFirst = await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Succeeded,
            retryDelay: null,
            cancellationToken: AbortToken
        );
        sealedFirst.Should().BeTrue("the transition to Succeeded must win against a fresh row");

        // when — the late shutdown flush tries to move the sealed row back to Delayed.
        await storage.ChangePublishStateToDelayedAsync([storedMessage], AbortToken);

        // then — the row must remain terminal: a follow-up state change is still rejected by the
        // terminal guard (a Delayed row would have accepted it) and the retry pickup never sees it.
        var lateChange = await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Scheduled,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        lateChange.Should().BeFalse("the terminal seal must survive a late scheduler flush");

        var retriable = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Fact]
    public virtual async Task should_ignore_unknown_storage_ids_when_flushing_delayed_state()
    {
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given — one live row plus an id with no backing row (e.g. the row was pruned between the
        // dispatcher snapshotting its scheduler queue and the shutdown flush running).
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "delayed-unknown-id",
            CreateMessage(),
            cancellationToken: AbortToken
        );

        // when
        var unknown = _CopyMessage(storedMessage);
        unknown.StorageId = Guid.NewGuid();
        var act = async () => await storage.ChangePublishStateToDelayedAsync([storedMessage, unknown], AbortToken);

        // then
        await act.Should().NotThrowAsync("missing rows must be skipped, not faulted on");
    }

    [Fact]
    public virtual async Task should_get_published_messages_of_need_retry()
    {
        // given
        var storage = GetStorage();
        // when
        var result = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);

        // then
        result.Should().NotBeNull();
    }

    [Fact]
    public virtual async Task should_get_received_messages_of_need_retry()
    {
        // given
        var storage = GetStorage();
        // when
        var result = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);

        // then
        result.Should().NotBeNull();
    }

    [Fact]
    public virtual Task should_claim_published_retry_messages_by_lane_and_apply_batch_per_lane()
    {
        return _ShouldClaimRetryMessagesByLaneAsync(published: true);
    }

    [Fact]
    public virtual Task should_claim_received_retry_messages_by_lane_and_apply_batch_per_lane()
    {
        return _ShouldClaimRetryMessagesByLaneAsync(published: false);
    }

    [Fact]
    public virtual Task should_preserve_unsupported_lane_without_starving_published_retry()
    {
        return _ShouldPreserveUnsupportedLaneWithoutStarvingRetryAsync(published: true);
    }

    [Fact]
    public virtual Task should_preserve_unsupported_lane_without_starving_received_retry()
    {
        return _ShouldPreserveUnsupportedLaneWithoutStarvingRetryAsync(published: false);
    }

    [Guarantee("MSG-STORE-03")]
    [Fact]
    public virtual async Task should_delete_expired_messages()
    {
        // Skip if storage doesn't support expiration
        if (!Capabilities.SupportsExpiration)
        {
            Assert.Skip("Storage does not support message expiration");
        }

        // given
        var storage = GetStorage();
        var tableNames = GetTableNames();
        var tableName = tableNames.GetPublishedTableName();
        var timeout = DateTimeOffset.UtcNow.AddMinutes(-10);

        // when
        var deletedCount = await storage.DeleteExpiresAsync(tableName, timeout, 100, AbortToken);

        // then
        deletedCount.Should().BeGreaterThanOrEqualTo(0);
    }

    [Guarantee("MSG-STORE-03")]
    [Fact]
    public virtual async Task should_not_delete_expired_failed_messages_with_pending_retry()
    {
        if (!Capabilities.SupportsExpiration || !Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not support expiration and monitoring roundtrip");
        }

        // given — Failed rows with a future NextRetryAt are retry-scheduled, not terminal poison.
        // Expiration cleanup must only delete Failed/Succeeded rows once NextRetryAt is cleared.
        var storage = GetStorage();
        var tableNames = GetTableNames();
        var expiredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var cleanupCutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        var retryDelay = RetryDelay.Exactly(TimeSpan.FromMinutes(10));
        var nextRetryAt = _Now().Add(retryDelay.Delay);

        var published = await storage.StoreMessageAsync(
            "retry-expiration-published",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        published.ExpiresAt = expiredAt;

        var publishedChanged = await storage.ChangePublishStateAsync(
            published,
            StatusName.Failed,
            retryDelay: retryDelay,
            cancellationToken: AbortToken
        );
        publishedChanged.Should().BeTrue();

        var received = await storage.StoreReceivedMessageAsync(
            "retry-expiration-received",
            "retry-expiration-group",
            CreateMessage(),
            AbortToken
        );
        received.ExpiresAt = expiredAt;

        var receivedChanged = await storage.ChangeReceiveStateAsync(
            received,
            StatusName.Failed,
            retryDelay: retryDelay,
            cancellationToken: AbortToken
        );
        receivedChanged.Should().BeTrue();

        // when
        var deletedPublished = await storage.DeleteExpiresAsync(
            tableNames.GetPublishedTableName(),
            cleanupCutoff,
            100,
            AbortToken
        );
        var deletedReceived = await storage.DeleteExpiresAsync(
            tableNames.GetReceivedTableName(),
            cleanupCutoff,
            100,
            AbortToken
        );

        // then
        deletedPublished.Should().Be(0);
        deletedReceived.Should().Be(0);

        var persistedPublished = await storage
            .GetMonitoringApi()
            .GetPublishedMessageAsync(published.StorageId, AbortToken);
        persistedPublished.Should().NotBeNull();
        persistedPublished!.NextRetryAt.Should().NotBeNull().And.BeCloseTo(nextRetryAt, TimeSpan.FromSeconds(1));

        var persistedReceived = await storage
            .GetMonitoringApi()
            .GetReceivedMessageAsync(received.StorageId, AbortToken);
        persistedReceived.Should().NotBeNull();
        persistedReceived!.NextRetryAt.Should().NotBeNull().And.BeCloseTo(nextRetryAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public virtual async Task should_delete_published_message()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync("delete-test", message, cancellationToken: AbortToken);

        // when
        var deletedCount = await storage.DeletePublishedMessageAsync(storedMessage.StorageId, AbortToken);

        // then
        deletedCount.Should().Be(1);
    }

    [Fact]
    public virtual async Task should_delete_received_message()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreReceivedMessageAsync("delete-test", "group", message, AbortToken);

        // when
        var deletedCount = await storage.DeleteReceivedMessageAsync(storedMessage.StorageId, AbortToken);

        // then
        deletedCount.Should().Be(1);
    }

    [Fact]
    public virtual Task should_get_monitoring_api()
    {
        // Skip if storage doesn't support monitoring API
        if (!Capabilities.SupportsMonitoringApi)
        {
            Assert.Skip("Storage does not support monitoring API");
        }

        // given
        var storage = GetStorage();

        // when
        var monitoringApi = storage.GetMonitoringApi();

        // then
        monitoringApi.Should().NotBeNull();
        return Task.CompletedTask;
    }

    [Fact]
    public virtual async Task should_handle_concurrent_storage_operations()
    {
        // Skip if storage doesn't support concurrent operations
        if (!Capabilities.SupportsConcurrentOperations)
        {
            Assert.Skip("Storage does not support concurrent operations");
        }

        // given
        var storage = GetStorage();
        var results = new ConcurrentBag<MediumMessage>();

        // when
        var tasks = Enumerable
            .Range(0, 20)
            .Select(async i =>
            {
                var message = CreateMessage();
                var result = await storage.StoreMessageAsync(
                    $"concurrent-messageName-{i}",
                    message,
                    cancellationToken: AbortToken
                );
                results.Add(result);
            });

        await Task.WhenAll(tasks);

        // then
        results.Should().HaveCount(20);
        results.Should().AllSatisfy(r => r.StorageId.Should().NotBe(Guid.Empty));
    }

    [Fact]
    public virtual async Task should_schedule_messages_of_delayed()
    {
        // Skip if storage doesn't support delayed scheduling
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given
        var storage = GetStorage();
        var scheduledMessages = new List<MediumMessage>();

        // when
        await storage.ScheduleMessagesOfDelayedAsync(
            (_, messages) =>
            {
                scheduledMessages.AddRange(messages);
                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        // then - should complete without exception
        scheduledMessages.Should().NotBeNull();
    }

    [Guarantee("MSG-RETRY-08")]
    [Fact]
    public virtual async Task should_claim_delayed_messages_atomically_when_capability_supported()
    {
        var storage = GetStorage();
        if (storage is not IDelayedMessageClaimStorage claimStorage)
        {
            Assert.Skip("Storage does not support atomic delayed-message claiming");
            return;
        }

        var now = TimeProvider.GetUtcNow();
        var later = await storage.StoreMessageAsync(
            "delayed-claim-later",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                ExpiresAt = now.AddSeconds(30),
            },
            cancellationToken: AbortToken
        );
        var earlier = await storage.StoreMessageAsync(
            "delayed-claim-earlier",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                ExpiresAt = now.AddSeconds(20),
            },
            cancellationToken: AbortToken
        );
        later.ExpiresAt = now.AddSeconds(30);
        earlier.ExpiresAt = now.AddSeconds(20);
        (await storage.ChangePublishStateAsync(later, StatusName.Delayed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        (await storage.ChangePublishStateAsync(earlier, StatusName.Delayed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();

        var claimed = await claimStorage.ClaimDelayedMessagesAsync(AbortToken);

        claimed.Select(message => message.StorageId).Should().Equal(earlier.StorageId, later.StorageId);
        claimed.Should().AllSatisfy(message => message.Lease.State.Should().Be(RowLeaseState.Active));
        (await claimStorage.ClaimDelayedMessagesAsync(AbortToken))
            .Should()
            .BeEmpty("the live claim lease must fence an immediate re-poll");
    }

    [Fact]
    public virtual async Task should_keep_early_delayed_claim_lease_alive_until_dispatch()
    {
        var storage = GetStorage();
        if (storage is not IDelayedMessageClaimStorage claimStorage)
        {
            Assert.Skip("Storage does not support atomic delayed-message claiming");
            return;
        }

        var dispatchTimeout = TimeSpan.FromSeconds(1);
        if (!TrySetDispatchTimeout(dispatchTimeout))
        {
            Assert.Skip("Storage does not expose mutable dispatch-timeout options");
            return;
        }

        var expiresAt = TimeProvider.GetUtcNow().AddSeconds(30);
        var stored = await storage.StoreMessageAsync(
            "delayed-claim-short-timeout",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                ExpiresAt = expiresAt,
            },
            cancellationToken: AbortToken
        );
        stored.ExpiresAt = expiresAt;
        (await storage.ChangePublishStateAsync(stored, StatusName.Delayed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();

        var claimed = await claimStorage.ClaimDelayedMessagesAsync(AbortToken);

        var winner = claimed.Should().ContainSingle().Subject;
        winner.StorageId.Should().Be(stored.StorageId);
        winner.Lease.State.Should().Be(RowLeaseState.Active);
        // The lease expiry is persisted at the storage clock's granularity (PostgreSQL truncates to microseconds),
        // so allow up to 1 microsecond of downward truncation from the tick-precision expected value.
        winner
            .Lease.ExpiresAt!.Value.Should()
            .BeOnOrAfter(expiresAt.Add(dispatchTimeout) - TimeSpan.FromMicroseconds(1));
    }

    [Fact]
    public virtual async Task should_clear_claim_lease_when_flushing_delayed_state()
    {
        var storage = GetStorage();
        if (storage is not IDelayedMessageClaimStorage claimStorage)
        {
            Assert.Skip("Storage does not support atomic delayed-message claiming");
            return;
        }

        // A long dispatch timeout makes the claim lease clearly future-dated, so a stale (un-cleared) lease would
        // fence the row from re-claim on restart. The graceful-shutdown flush must release the lease so the row
        // is immediately re-claimable — otherwise the delayed message is delivered up to DispatchTimeout late.
        var dispatchTimeout = TimeSpan.FromSeconds(120);
        if (!TrySetDispatchTimeout(dispatchTimeout))
        {
            Assert.Skip("Storage does not expose mutable dispatch-timeout options");
            return;
        }

        var expiresAt = TimeProvider.GetUtcNow().AddSeconds(30);
        var stored = await storage.StoreMessageAsync(
            "delayed-claim-flush-clears-lease",
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
                ExpiresAt = expiresAt,
            },
            cancellationToken: AbortToken
        );
        stored.ExpiresAt = expiresAt;
        (await storage.ChangePublishStateAsync(stored, StatusName.Delayed, cancellationToken: AbortToken))
            .Should()
            .BeTrue();

        // Claim it — stamps a future-dated ownership lease and moves it to Queued.
        var claimed = await claimStorage.ClaimDelayedMessagesAsync(AbortToken);
        claimed.Should().ContainSingle().Which.StorageId.Should().Be(stored.StorageId);

        // Flush it back to Delayed, exactly as the graceful-shutdown scheduler flush does.
        await storage.ChangePublishStateToDelayedAsync([claimed[0]], AbortToken);

        // The flush must clear the lease so the row is immediately re-claimable. With a stale lease this re-poll
        // returns empty (the message would wait out DispatchTimeout before re-dispatch).
        var reclaimed = await claimStorage.ClaimDelayedMessagesAsync(AbortToken);
        reclaimed
            .Should()
            .ContainSingle("the graceful-shutdown flush must release the claim lease for immediate re-scheduling")
            .Which.StorageId.Should()
            .Be(stored.StorageId);
    }

    [Guarantee("MSG-RETRY-08")]
    [Fact]
    public virtual async Task should_return_disjoint_winners_to_concurrent_delayed_claimers()
    {
        var storage = GetStorage();
        if (storage is not IDelayedMessageClaimStorage claimStorage)
        {
            Assert.Skip("Storage does not support atomic delayed-message claiming");
            return;
        }

        const int messageCount = 8;
        var now = TimeProvider.GetUtcNow();
        var storageIds = new HashSet<Guid>();
        for (var index = 0; index < messageCount; index++)
        {
            var expiresAt = now.AddSeconds(10 + index);
            var stored = await storage.StoreMessageAsync(
                $"concurrent-delayed-claim-{index}",
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = CreateMessage(),
                    Content = string.Empty,
                    Lane = MessageLane.Bus,
                    ExpiresAt = expiresAt,
                },
                cancellationToken: AbortToken
            );
            stored.ExpiresAt = expiresAt;
            (await storage.ChangePublishStateAsync(stored, StatusName.Delayed, cancellationToken: AbortToken))
                .Should()
                .BeTrue();
            storageIds.Add(stored.StorageId);
        }

        var claims = await Task.WhenAll(
            claimStorage.ClaimDelayedMessagesAsync(AbortToken).AsTask(),
            claimStorage.ClaimDelayedMessagesAsync(AbortToken).AsTask()
        );
        var claimedIds = claims.SelectMany(messages => messages).Select(message => message.StorageId).ToArray();

        claimedIds.Should().HaveCount(messageCount).And.OnlyHaveUniqueItems();
        claimedIds.Should().BeEquivalentTo(storageIds);
    }

    [Fact]
    public virtual async Task should_store_message_with_transaction()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();

        // when — null transaction path (provider-specific transaction tests should cover the real path)
        var result = await storage.StoreMessageAsync("transaction-test", message, transaction: null, AbortToken);

        // then
        result.Should().NotBeNull();
        result.StorageId.Should().NotBe(Guid.Empty);
        result.Origin.Should().BeSameAs(message);
        result.Retries.Should().Be(0);
    }

    [Fact]
    public virtual async Task should_handle_message_state_transitions()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync("state-transition", message, cancellationToken: AbortToken);

        // when - transition through states
        await storage.ChangePublishStateAsync(storedMessage, StatusName.Scheduled, cancellationToken: AbortToken);
        await storage.ChangePublishStateAsync(storedMessage, StatusName.Succeeded, cancellationToken: AbortToken);

        // then - no exception thrown
        storedMessage.Should().NotBeNull();
    }

    [Fact]
    public virtual async Task should_handle_failed_message_state()
    {
        // given
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync("failed-state", message, cancellationToken: AbortToken);

        // when
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        // then — the failed message should appear in retry results once its scheduled retry time is due.
        var retriable = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        retriable.Should().Contain(m => m.StorageId == storedMessage.StorageId);
    }

    // -------------------------------------------------------------------------
    // Negative NextRetryAt filter cases — Failed messages must not be picked up
    // unless NextRetryAt is in the past. Mirrors the partial-index predicates.
    // -------------------------------------------------------------------------

    [Guarantee("MSG-RETRY-01")]
    [Fact]
    public virtual async Task should_not_return_published_message_with_failed_status_and_null_next_retry_at()
    {
        // given — a Failed message with NextRetryAt = NULL represents a permanent failure
        // (Stop classification). It must NOT be returned by the retry-pickup query.
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync(
            "failed-null-next-retry",
            message,
            cancellationToken: AbortToken
        );

        // when
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: null,
            cancellationToken: AbortToken
        );

        // then
        var retriable = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-STORE-01")]
    [Fact]
    public virtual async Task should_seal_succeeded_published_message_against_state_change_and_retry_pickup()
    {
        // given — Succeeded with NextRetryAt = NULL is the terminal fingerprint written after a
        // successful dispatch. This is the double-dispatch closure: the commit-edge drain and the
        // relay sweep can both attempt the same row in a narrow window, so once one of them seals
        // it, the row must reject any late state change AND never be returned by the retry pickup.
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync(
            "succeeded-terminal-seal",
            message,
            cancellationToken: AbortToken
        );

        var sealedFirst = await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Succeeded,
            retryDelay: null,
            cancellationToken: AbortToken
        );
        sealedFirst.Should().BeTrue("the first transition to Succeeded must win against a fresh row");

        // when — a late writer (the losing side of the drain/relay race) tries to flip the row back.
        var lateChange = await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Scheduled,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        // then — the terminal guard rejects the write and the pickup never re-sends the row.
        lateChange.Should().BeFalse("a Succeeded row with no scheduled retry is terminal");

        var retriable = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-RETRY-01")]
    [Fact]
    public virtual async Task should_not_return_published_message_with_future_next_retry_at()
    {
        // given — a Failed message scheduled for the future must NOT be returned until its
        // retry time is due (the query predicate is NextRetryAt <= now()).
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreMessageAsync(
            "failed-future-next-retry",
            message,
            cancellationToken: AbortToken
        );

        // when
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromHours(1)),
            cancellationToken: AbortToken
        );

        // then
        var retriable = await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-RETRY-01")]
    [Fact]
    public virtual async Task should_not_return_received_message_with_failed_status_and_null_next_retry_at()
    {
        // given — a Failed received message with NextRetryAt = NULL must NOT be returned.
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "failed-null-next-retry",
            "test-group",
            message,
            AbortToken
        );

        // when
        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: null,
            cancellationToken: AbortToken
        );

        // then
        var retriable = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Fact]
    public virtual async Task should_not_return_received_message_with_future_next_retry_at()
    {
        // given — a Failed received message scheduled for the future must NOT be returned
        // until its retry time is due.
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "failed-future-next-retry",
            "test-group",
            message,
            AbortToken
        );

        // when
        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromHours(1)),
            cancellationToken: AbortToken
        );

        // then
        var retriable = await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        retriable.Should().NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-RETRY-01")]
    [Fact]
    public virtual async Task should_not_return_leased_published_message_until_lease_expires()
    {
        // Verifies the lease/pickup contract:
        //   1. A live lease excludes the row from retry pickup.
        //   2. After the lease window elapses, the row is eligible again.
        //
        // The lease-contention guard from PR #254 review #15 rejects an attempt to overwrite an
        // active lease with a past timestamp — so the old "negative-timestamp trick" no longer
        // works. The test instead writes a short real-clock lease and waits for it to expire,
        // matching how production code would observe lease expiry.
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "leased-published",
            CreateMessage(),
            cancellationToken: AbortToken
        );

        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        var leaseWindow = TimeSpan.FromMilliseconds(500);
        var leased = await storage.LeasePublishAsync(storedMessage, leaseWindow, AbortToken);

        leased.Should().BeTrue();
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == storedMessage.StorageId);

        await _ElapseAsync(leaseWindow + TimeSpan.FromMilliseconds(250));

        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(m => m.StorageId == storedMessage.StorageId);
    }

    [Fact]
    public virtual async Task should_not_return_leased_received_message_until_lease_expires()
    {
        // Asymmetric coverage parity with the published-lease test above. See that method for
        // the rationale behind the short real-clock lease window.
        var storage = GetStorage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "leased-received",
            "test-group",
            CreateMessage(),
            AbortToken
        );

        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        var leaseWindow = TimeSpan.FromMilliseconds(500);
        var leased = await storage.LeaseReceiveAsync(storedMessage, leaseWindow, AbortToken);

        leased.Should().BeTrue();
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == storedMessage.StorageId);

        await _ElapseAsync(leaseWindow + TimeSpan.FromMilliseconds(250));

        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .Contain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-LEASE-03")]
    [Fact]
    public virtual async Task should_use_database_clock_when_reclaiming_published_retry_lease()
    {
        var fastClockStorage = _CreateRelationalClockSkewStorage();

        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "db-clock-published-retry",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        (await storage.LeasePublishAsync(storedMessage, TimeSpan.FromMinutes(30), AbortToken)).Should().BeTrue();

        (await fastClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    public virtual async Task should_stamp_fresh_dispatch_lease_from_database_clock(bool published, bool reserveAttempt)
    {
        var skewedStorage = _CreateRelationalClockSkewStorage();
        var databaseTimeBefore = await GetDatabaseUtcNowAsync(AbortToken);
        if (databaseTimeBefore is null)
        {
            Assert.Skip("Storage does not expose a relational database-clock test seam");
        }

        var storage = GetStorage();
        var message = published
            ? await storage.StoreMessageAsync("db-clock-dispatch-lease", CreateMessage(), cancellationToken: AbortToken)
            : await storage.StoreReceivedMessageAsync(
                "db-clock-dispatch-lease",
                "db-clock-dispatch-group",
                CreateMessage(),
                AbortToken
            );
        var originalOwner = NodeMembership.SetIdentity($"database-clock-{published}-{reserveAttempt}");
        var leaseDuration = TimeSpan.FromSeconds(5);
        message.InlineAttempts = reserveAttempt ? 1 : 0;

        var acquired = (published, reserveAttempt) switch
        {
            (true, false) => await skewedStorage.LeasePublishAsync(message, leaseDuration, AbortToken),
            (true, true) => await skewedStorage.LeasePublishAndReserveAttemptAsync(
                message,
                leaseDuration,
                originalInlineAttempts: 0,
                AbortToken
            ),
            (false, false) => await skewedStorage.LeaseReceiveAsync(message, leaseDuration, AbortToken),
            (false, true) => await skewedStorage.LeaseReceiveAndReserveAttemptAsync(
                message,
                leaseDuration,
                originalInlineAttempts: 0,
                AbortToken
            ),
        };

        var databaseTimeAfter = await GetDatabaseUtcNowAsync(AbortToken);
        var persisted = await GetPersistedLeaseIdentityAsync(published, message.StorageId, AbortToken);
        acquired.Should().BeTrue();
        databaseTimeAfter.Should().NotBeNull();
        persisted.Should().NotBeNull();
        var persistedLease = persisted!.Value;
        var databaseTimeBeforeUtc = new DateTimeOffset(
            DateTime.SpecifyKind(databaseTimeBefore.Value, DateTimeKind.Utc),
            TimeSpan.Zero
        );
        var databaseTimeAfterUtc = new DateTimeOffset(
            DateTime.SpecifyKind(databaseTimeAfter!.Value, DateTimeKind.Utc),
            TimeSpan.Zero
        );
        message.Lease.Generation.Should().Be(persistedLease.LeaseGeneration);
        message.Lease.State.Should().Be(RowLeaseState.Active);
        persistedLease.LeaseState.Should().Be((short)RowLeaseState.Active);
        message.Lease.ExpiresAt.Should().Be(persistedLease.LeaseExpiresAt);
        message.Lease.Holder.Should().Be(persistedLease.LeaseHolder).And.Be(NodeMembership.OwnerTag(originalOwner));
        message
            .Lease.ExpiresAt.Should()
            .BeOnOrAfter(databaseTimeBeforeUtc.Add(leaseDuration))
            .And.BeOnOrBefore(databaseTimeAfterUtc.Add(leaseDuration));

        NodeMembership.SetIdentity("database-clock-contender");
        var reacquired = published
            ? await skewedStorage.LeasePublishAsync(message, leaseDuration, AbortToken)
            : await skewedStorage.LeaseReceiveAsync(message, leaseDuration, AbortToken);
        reacquired.Should().BeFalse("the database-authored lease is still active");
    }

    [Fact]
    public virtual async Task should_use_database_clock_when_reclaiming_received_retry_lease()
    {
        var fastClockStorage = _CreateRelationalClockSkewStorage();

        var storage = GetStorage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "db-clock-received-retry",
            "db-clock-group",
            CreateMessage(),
            AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        (await storage.LeaseReceiveAsync(storedMessage, TimeSpan.FromMinutes(30), AbortToken)).Should().BeTrue();

        (await fastClockStorage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == storedMessage.StorageId);
    }

    [Fact]
    public virtual async Task should_use_database_clock_when_fast_forwarding_dead_owner_lease()
    {
        var fastClockStorage = _CreateRelationalClockSkewStorage();

        var deadOwner = NodeMembership.SetIdentity("db-clock-dead-owner");
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "db-clock-dead-owner-reclaim",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        (await storage.LeasePublishAsync(storedMessage, TimeSpan.FromMinutes(30), AbortToken)).Should().BeTrue();

        (await fastClockStorage.ReclaimDeadPublishedOwnersAsync([NodeMembership.OwnerTag(deadOwner)], AbortToken))
            .Should()
            .Be(1);
        (await fastClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(m => m.StorageId == storedMessage.StorageId);
    }

    [Guarantee("MSG-LEASE-03")]
    [Fact]
    public virtual async Task should_stamp_retry_lease_from_database_clock()
    {
        var fastClockStorage = _CreateRelationalClockSkewStorage();
        var storage = GetStorage();
        var storedMessage = await storage.StoreMessageAsync(
            "db-clock-retry-stamp",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        var claimed = (await fastClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(m => m.StorageId == storedMessage.StorageId)
            .Subject;

        claimed
            .Lease.ExpiresAt.Should()
            .BeAfter(DateTimeOffset.UtcNow)
            .And.BeBefore(DateTimeOffset.UtcNow.AddMinutes(10));
    }

    [Guarantee("MSG-LEASE-03")]
    [Fact]
    public virtual async Task should_decide_published_retry_due_on_database_clock()
    {
        // The application clocks are an hour off the database's in both directions; only the database clock decides.
        var lateClockStorage = _CreateRelationalSchedulingClockStorage().Storage;
        var fastClockStorage = _CreateRelationalClockSkewStorage();
        var storage = GetStorage();
        var due = await storage.StoreMessageAsync(
            "db-clock-due-published",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        var notDue = await storage.StoreMessageAsync(
            "db-clock-not-due-published",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            due,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(
            notDue,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(30)),
            cancellationToken: AbortToken
        );

        // The behind clock claims first: a claim leases what it returns, so the other would take the due row.
        (await lateClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(m => m.StorageId == due.StorageId, "an application clock running behind must not hold it back");
        (await fastClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(
                m => m.StorageId == notDue.StorageId,
                "an application clock running ahead must not make it due"
            );
    }

    [Guarantee("MSG-LEASE-03")]
    [Fact]
    public virtual async Task should_decide_received_retry_due_on_database_clock()
    {
        var lateClockStorage = _CreateRelationalSchedulingClockStorage().Storage;
        var fastClockStorage = _CreateRelationalClockSkewStorage();
        var storage = GetStorage();
        var due = await storage.StoreReceivedMessageAsync(
            "db-clock-due-received",
            "db-clock-group",
            CreateMessage(),
            AbortToken
        );
        var notDue = await storage.StoreReceivedMessageAsync(
            "db-clock-not-due-received",
            "db-clock-group",
            CreateMessage(),
            AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            due,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        await storage.ChangeReceiveStateAsync(
            notDue,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(30)),
            cancellationToken: AbortToken
        );

        // The behind clock claims first: a claim leases what it returns, so the other would take the due row.
        (await lateClockStorage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .Contain(m => m.StorageId == due.StorageId, "an application clock running behind must not hold it back");
        (await fastClockStorage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(
                m => m.StorageId == notDue.StorageId,
                "an application clock running ahead must not make it due"
            );
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public virtual async Task should_make_core_scheduled_retry_due_after_its_delay_on_database_clock(
        bool published,
        bool applicationClockAhead
    )
    {
        var skew = applicationClockAhead ? TimeSpan.FromHours(1) : TimeSpan.FromHours(-1);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.Add(skew));
        var skewedStorage = CreateStorageWithTimeProvider(clock);
        if (skewedStorage is null)
        {
            Assert.Skip("Storage does not expose a relational clock-skew test seam");
        }

        var storage = GetStorage();
        var message = published
            ? await storage.StoreMessageAsync("db-clock-core-retry", CreateMessage(), cancellationToken: AbortToken)
            : await storage.StoreReceivedMessageAsync(
                "db-clock-core-retry",
                "db-clock-core-retry-group",
                CreateMessage(),
                AbortToken
            );
        var leased = published
            ? await skewedStorage.LeasePublishAsync(message, TimeSpan.FromMinutes(1), AbortToken)
            : await skewedStorage.LeaseReceiveAsync(message, TimeSpan.FromMinutes(1), AbortToken);
        leased.Should().BeTrue();

        // The inline budget is spent, so Core hands the row to the persisted-retry processor after the delay. A publish
        // takes it from the host retry strategy; a consume takes it from the consumer's failure policy.
        var policy = new MessagingOptions().RetryPolicy;
        var retryDelay = TimeSpan.FromSeconds(3);
        var state = published
            ? Headless.Messaging.Retry.RetryHelper.ResolveNextState(
                Headless.Messaging.Retry.MessagingRetryDecision.Continue(retryDelay),
                inlineRetries: policy.RetryStrategy.MaxRetryAttempts,
                policy
            )
            : Headless.Messaging.Retry.RetryHelper.ResolveNextState(
                Headless.Messaging.Retry.MessagingRetryDecision.Continue(retryDelay),
                retries: message.Retries,
                inlineRetries: 0,
                new Headless.Messaging.Retry.ConsumeRetryBudget(
                    new Headless.Reliability.FailurePolicyBuilder().Delayed(1, retryDelay, retryDelay).Build()
                ),
                policy.InitialDispatchGrace
            );
        state.IsInlineRetryInFlight.Should().BeFalse();
        var originalRetries = message.Retries;
        message.Retries++;

        var databaseTimeBefore = await _GetDatabaseUtcNowOrSkipAsync();
        var changed = published
            ? await skewedStorage.ChangePublishRetryStateAsync(
                message,
                state.NextStatus,
                MessageContentWrite.Preserve,
                state.NextRetry,
                keepLease: false,
                originalRetries,
                originalInlineAttempts: message.InlineAttempts,
                AbortToken
            )
            : await skewedStorage.ChangeReceiveRetryStateAsync(
                message,
                state.NextStatus,
                MessageContentWrite.Preserve,
                state.NextRetry,
                keepLease: false,
                originalRetries,
                originalInlineAttempts: message.InlineAttempts,
                AbortToken
            );
        var databaseTimeAfter = await _GetDatabaseUtcNowOrSkipAsync();
        changed.Should().BeTrue();

        var monitoring = storage.GetMonitoringApi();
        var persisted = published
            ? await monitoring.GetPublishedMessageAsync(message.StorageId, AbortToken)
            : await monitoring.GetReceivedMessageAsync(message.StorageId, AbortToken);
        persisted.Should().NotBeNull();
        persisted!
            .NextRetryAt.Should()
            .NotBeNull()
            .And.BeOnOrAfter(databaseTimeBefore.Add(retryDelay))
            .And.BeOnOrBefore(databaseTimeAfter.Add(retryDelay), "the delay runs on the database clock");
        (await _PickUpRetriesAsync(skewedStorage, published))
            .Should()
            .NotContain(m => m.StorageId == message.StorageId, "the delay has not elapsed on the database");

        await Task.Delay(
            persisted.NextRetryAt!.Value - databaseTimeBefore + TimeSpan.FromMilliseconds(250),
            AbortToken
        );

        (await _PickUpRetriesAsync(skewedStorage, published))
            .Should()
            .Contain(m => m.StorageId == message.StorageId, "the delay has elapsed on the database");
    }

    [Fact]
    public virtual async Task should_schedule_growing_consume_delayed_retries_from_the_storage_clock()
    {
        // given — a consumer that waits 1, 2, then (capped) 3 minutes. Each failed delayed attempt persists its delay
        // as a duration that the store adds to its own clock, so NextRetryAt - storage now is the policy delay.
        var policy = new Headless.Reliability.FailurePolicyBuilder()
            .Delayed(4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3))
            .Build();
        var budget = new Headless.Messaging.Retry.ConsumeRetryBudget(policy);
        var grace = new MessagingOptions().RetryPolicy.InitialDispatchGrace;
        var storage = GetStorage();
        var message = await storage.StoreReceivedMessageAsync(
            "growing-consume-retry",
            "growing-consume-retry-group",
            CreateMessage(),
            AbortToken
        );
        var monitoring = storage.GetMonitoringApi();
        var observed = new List<TimeSpan>();

        for (var n = 1; n <= 4; n++)
        {
            (await storage.LeaseReceiveAsync(message, TimeSpan.FromMinutes(1), AbortToken)).Should().BeTrue();
            var expected = policy.GetDelayedRetryBaseDelay(n);
            var state = Headless.Messaging.Retry.RetryHelper.ResolveNextState(
                Headless.Messaging.Retry.MessagingRetryDecision.Continue(expected),
                retries: message.Retries,
                inlineRetries: 0,
                budget,
                grace
            );
            state.IsInlineRetryInFlight.Should().BeFalse();
            var originalRetries = message.Retries;
            message.Retries++;

            var before = await _StorageNowAsync();
            var changed = await storage.ChangeReceiveRetryStateAsync(
                message,
                state.NextStatus,
                MessageContentWrite.Preserve,
                state.NextRetry,
                keepLease: false,
                originalRetries,
                originalInlineAttempts: message.InlineAttempts,
                AbortToken
            );
            var after = await _StorageNowAsync();
            changed.Should().BeTrue();

            var persisted = await monitoring.GetReceivedMessageAsync(message.StorageId, AbortToken);
            persisted!.Retries.Should().Be(n);
            persisted
                .NextRetryAt.Should()
                .NotBeNull()
                .And.BeOnOrAfter(before.Add(expected))
                .And.BeOnOrBefore(after.Add(expected), "delayed retry {0} is due its delay after the storage clock", n);
            observed.Add(persisted.NextRetryAt!.Value - before);
        }

        // then — the delay doubles per attempt until the cap, then stays there.
        observed[1].Should().BeGreaterThan(observed[0]);
        observed[2].Should().BeGreaterThan(observed[1]);
        observed[3].Should().BeCloseTo(observed[2], TimeSpan.FromSeconds(5));
    }

    private async Task<DateTimeOffset> _StorageNowAsync()
    {
        var databaseTime = await GetDatabaseUtcNowAsync(AbortToken);
        return databaseTime is { } utc
            ? new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero)
            : TimeProvider.GetUtcNow();
    }

    private static async Task<IEnumerable<MediumMessage>> _PickUpRetriesAsync(IDataStorage storage, bool published)
    {
        return published
            ? await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
            : await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
    }

    private async Task<DateTimeOffset> _GetDatabaseUtcNowOrSkipAsync()
    {
        var databaseTime = await GetDatabaseUtcNowAsync(AbortToken);
        if (databaseTime is null)
        {
            Assert.Skip("Storage does not expose a relational database-clock test seam");
        }

        return new DateTimeOffset(DateTime.SpecifyKind(databaseTime.Value, DateTimeKind.Utc), TimeSpan.Zero);
    }

    [Guarantee("MSG-RETRY-07")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public virtual async Task should_stamp_initial_dispatch_grace_from_database_clock(bool published)
    {
        var lateClockStorage = _CreateRelationalSchedulingClockStorage().Storage;
        var before = DateTimeOffset.UtcNow;

        var stored = published
            ? await lateClockStorage.StoreMessageAsync("db-clock-grace", CreateMessage(), cancellationToken: AbortToken)
            : await lateClockStorage.StoreReceivedMessageAsync(
                "db-clock-grace",
                "db-clock-grace-group",
                CreateMessage(),
                AbortToken
            );

        // The container clock and the test host clock agree to well within a minute; the skew is an hour.
        stored.Added.Should().BeCloseTo(before, TimeSpan.FromMinutes(1));
        stored.NextRetryAt.Should().NotBeNull();
        (stored.NextRetryAt!.Value - stored.Added).Should().Be(new MessagingOptions().RetryPolicy.InitialDispatchGrace);
        var pickedUp = published
            ? await lateClockStorage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
            : await lateClockStorage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken);
        pickedUp.Should().NotContain(m => m.StorageId == stored.StorageId, "the grace has not elapsed on the database");
    }

    [Guarantee("MSG-RETRY-08")]
    [Fact]
    public virtual async Task should_decide_delayed_message_due_on_database_clock()
    {
        var lateClockStorage = _CreateRelationalSchedulingClockStorage().Storage;
        var fastClockStorage = _CreateRelationalClockSkewStorage();
        if (
            lateClockStorage is not IDelayedMessageClaimStorage lateClaimer
            || fastClockStorage is not IDelayedMessageClaimStorage fastClaimer
        )
        {
            Assert.Skip("Storage does not support atomic delayed-message claiming");
            return;
        }

        var notDue = await fastClockStorage.StoreScheduledMessageAsync(
            "db-clock-delayed-not-due",
            _CreateScheduledEnvelope(),
            DateTimeOffset.UtcNow.AddMinutes(30),
            cancellationToken: AbortToken
        );
        // Ninety seconds out: past the one-minute window that stores a message as Queued for its publisher, inside
        // the two-minute window the delayed claim looks ahead.
        var due = await lateClockStorage.StoreScheduledMessageAsync(
            "db-clock-delayed-due",
            _CreateScheduledEnvelope(),
            DateTimeOffset.UtcNow.AddSeconds(90),
            cancellationToken: AbortToken
        );

        // The behind clock claims first: a claim leases what it returns, so the other would take the due row.
        (await lateClaimer.ClaimDelayedMessagesAsync(AbortToken))
            .Should()
            .Contain(m => m.StorageId == due.StorageId, "an application clock running behind must not hold it back");
        (await fastClaimer.ClaimDelayedMessagesAsync(AbortToken))
            .Should()
            .NotContain(
                m => m.StorageId == notDue.StorageId,
                "an application clock running ahead must not make it due"
            );
    }

    private MediumMessage _CreateScheduledEnvelope()
    {
        return new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = CreateMessage(),
            Content = string.Empty,
            Lane = MessageLane.Bus,
        };
    }

    [Fact]
    public virtual async Task should_return_unstored_snapshot_when_redelivery_hits_active_receive_lease()
    {
        var storage = GetStorage();
        var message = CreateMessage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "active-lease-redelivery",
            "test-group",
            message,
            AbortToken
        );

        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );
        var leased = await storage.LeaseReceiveAsync(storedMessage, TimeSpan.FromMinutes(5), AbortToken);
        var beforeRedelivery = Capabilities.SupportsMonitoringApi
            ? await storage.GetMonitoringApi().GetReceivedMessageAsync(storedMessage.StorageId, AbortToken)
            : null;

        var redelivery = await storage.StoreReceivedMessageAsync(
            "active-lease-redelivery",
            "test-group",
            message,
            AbortToken
        );

        leased.Should().BeTrue();
        redelivery.StorageId.Should().NotBe(storedMessage.StorageId);
        redelivery.Lease.State.Should().NotBe(RowLeaseState.Active);
        (await storage.LeaseReceiveAsync(redelivery, TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .BeFalse("the guard-blocked upsert returned an unpersisted candidate");

        if (beforeRedelivery is not null)
        {
            var afterRedelivery = await storage
                .GetMonitoringApi()
                .GetReceivedMessageAsync(storedMessage.StorageId, AbortToken);
            afterRedelivery.Should().NotBeNull();
            afterRedelivery!.Content.Should().Be(beforeRedelivery.Content);
            afterRedelivery.Lease.Should().Be(beforeRedelivery.Lease);
            afterRedelivery.Retries.Should().Be(beforeRedelivery.Retries);
            afterRedelivery.ExceptionInfo.Should().Be(beforeRedelivery.ExceptionInfo);
        }
    }

    [Fact]
    public virtual async Task should_return_the_rows_counters_and_history_when_a_redelivery_rewrites_a_due_row()
    {
        // given: a row whose first attempt failed, persisted for a retry that is due now
        var storage = GetStorage();
        var message = CreateMessage();
        var stored = await storage.StoreReceivedMessageAsync("due-redelivery", "test-group", message, AbortToken);
        await _FailReceivedAttemptAsync(storage, stored, RetryDelay.Exactly(TimeSpan.Zero));

        // when: the broker delivers the message again
        var redelivery = await storage.StoreReceivedMessageAsync("due-redelivery", "test-group", message, AbortToken);

        // then: the redelivery carries the row's own counters, so its lease-and-reserve matches the row
        redelivery.StorageId.Should().Be(stored.StorageId);
        redelivery.Retries.Should().Be(1);
        redelivery.InlineAttempts.Should().Be(1);
        var original = redelivery.InlineAttempts;
        redelivery.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(redelivery, TimeSpan.FromMinutes(1), original, AbortToken))
            .Should()
            .BeTrue("the redelivery runs the row it rewrote");

        // and: the rewrite kept the row's failure history
        if (Capabilities.SupportsMonitoringApi)
        {
            var row = await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken);
            row.Should().NotBeNull();
            row!.Retries.Should().Be(1);
            row.ExceptionInfo.Should().Be(_RedeliveryFailure);
        }
    }

    [Fact]
    public virtual async Task should_leave_a_row_waiting_for_its_retry_untouched_when_the_message_is_redelivered()
    {
        // given: a row whose first attempt failed, persisted for a retry an hour away
        var storage = GetStorage();
        var message = CreateMessage();
        var stored = await storage.StoreReceivedMessageAsync("pending-redelivery", "test-group", message, AbortToken);
        await _FailReceivedAttemptAsync(storage, stored, RetryDelay.Exactly(TimeSpan.FromHours(1)));
        var before = Capabilities.SupportsMonitoringApi
            ? await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken)
            : null;

        // when: the broker delivers the message again
        var redelivery = await storage.StoreReceivedMessageAsync(
            "pending-redelivery",
            "test-group",
            message,
            AbortToken
        );

        // then: the redelivery gets an unstored candidate, which cannot run the row ahead of its retry
        redelivery.StorageId.Should().NotBe(stored.StorageId);
        (await storage.LeaseReceiveAsync(redelivery, TimeSpan.FromMinutes(1), AbortToken))
            .Should()
            .BeFalse("the row waits for its planned retry");

        // and: the row keeps its retry, its retry count, and its failure history
        if (before is not null)
        {
            var after = await storage.GetMonitoringApi().GetReceivedMessageAsync(stored.StorageId, AbortToken);
            after.Should().NotBeNull();
            after!.StatusName.Should().Be(StatusName.Failed);
            after.NextRetryAt.Should().Be(before.NextRetryAt);
            after.Retries.Should().Be(1);
            after.ExceptionInfo.Should().Be(_RedeliveryFailure);
        }
    }

    private const string _RedeliveryFailure = "simulated handler failure";

    /// <summary>Runs one failed attempt on a stored row and persists it for a retry after <paramref name="delay"/>.</summary>
    private static async Task _FailReceivedAttemptAsync(IDataStorage storage, MediumMessage message, RetryDelay delay)
    {
        message.InlineAttempts++;
        (await storage.LeaseReceiveAndReserveAttemptAsync(message, TimeSpan.FromMinutes(1), 0, AbortToken))
            .Should()
            .BeTrue();

        message.Retries++;
        message.ExceptionInfo = _RedeliveryFailure;
        (
            await storage.ChangeReceiveRetryStateAsync(
                message,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                delay,
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 1,
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public virtual async Task should_reclaim_published_retry_row_owned_by_dead_node()
    {
        var storage = GetStorage();
        var deadOwner = NodeMembership.SetIdentity("dead-published-owner");
        var deadOwned = await _StoreFailedPublishedMessageAsync("dead-owned-published");
        var deadLease = await storage.LeasePublishAsync(deadOwned, TimeSpan.FromHours(1), AbortToken);
        deadLease.Should().BeTrue("the dead-owned row must be actively leased before reclaim runs");

        var liveOwner = NodeMembership.SetIdentity("live-published-owner");
        var liveOwned = await _StoreFailedPublishedMessageAsync("live-owned-published");
        var liveLease = await storage.LeasePublishAsync(liveOwned, TimeSpan.FromHours(1), AbortToken);
        liveLease.Should().BeTrue("the live-owned row must be actively leased before reclaim runs");

        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == deadOwned.StorageId || m.StorageId == liveOwned.StorageId);

        var reclaimed = await storage.ReclaimDeadPublishedOwnersAsync([NodeMembership.OwnerTag(deadOwner)], AbortToken);

        reclaimed.Should().Be(1);
        var retriable = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();
        retriable.Should().Contain(m => m.StorageId == deadOwned.StorageId);
        retriable.Should().NotContain(m => m.StorageId == liveOwned.StorageId);
        NodeMembership.OwnerTag(deadOwner).Should().NotBe(NodeMembership.OwnerTag(liveOwner));
    }

    [Fact]
    public virtual async Task should_reclaim_received_retry_row_owned_by_dead_node()
    {
        var storage = GetStorage();
        var deadOwner = NodeMembership.SetIdentity("dead-received-owner");
        var deadOwned = await _StoreFailedReceivedMessageAsync("dead-owned-received", "dead-group");
        var deadLease = await storage.LeaseReceiveAsync(deadOwned, TimeSpan.FromHours(1), AbortToken);
        deadLease.Should().BeTrue("the dead-owned row must be actively leased before reclaim runs");

        var liveOwner = NodeMembership.SetIdentity("live-received-owner");
        var liveOwned = await _StoreFailedReceivedMessageAsync("live-owned-received", "live-group");
        var liveLease = await storage.LeaseReceiveAsync(liveOwned, TimeSpan.FromHours(1), AbortToken);
        liveLease.Should().BeTrue("the live-owned row must be actively leased before reclaim runs");

        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == deadOwned.StorageId || m.StorageId == liveOwned.StorageId);

        var reclaimed = await storage.ReclaimDeadReceivedOwnersAsync([NodeMembership.OwnerTag(deadOwner)], AbortToken);

        reclaimed.Should().Be(1);
        var retriable = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)).ToList();
        retriable.Should().Contain(m => m.StorageId == deadOwned.StorageId);
        retriable.Should().NotContain(m => m.StorageId == liveOwned.StorageId);
        NodeMembership.OwnerTag(deadOwner).Should().NotBe(NodeMembership.OwnerTag(liveOwner));
    }

    [Fact]
    public virtual async Task should_not_reclaim_a_row_owned_by_the_same_identity_in_another_cluster()
    {
        // Two services share the messaging tables under different coordination clusters, and both run on one host,
        // so their node ids and incarnations coincide. One cluster declaring its own incarnation dead must not pull the
        // other cluster's live lease.
        var storage = GetStorage();
        NodeMembership.ClusterName = "billing";
        var identity = NodeMembership.SetIdentity("shared-host", incarnation: 3);
        var otherClusterOwned = await _StoreFailedPublishedMessageAsync("other-cluster-published");
        (await storage.LeasePublishAsync(otherClusterOwned, TimeSpan.FromHours(1), AbortToken)).Should().BeTrue();
        var otherClusterTag = NodeMembership.OwnerTag(identity);

        NodeMembership.ClusterName = "orders";
        var reclaimed = await storage.ReclaimDeadPublishedOwnersAsync([NodeMembership.OwnerTag(identity)], AbortToken);

        reclaimed.Should().Be(0);
        NodeMembership.OwnerTag(identity).Should().NotBe(otherClusterTag);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == otherClusterOwned.StorageId);
    }

    [Fact]
    public virtual async Task should_stamp_owner_on_claim()
    {
        var storage = GetStorage();
        var owner = NodeMembership.SetIdentity("claim-owner", incarnation: 7);
        var expectedOwner = NodeMembership.OwnerTag(owner);

        var published = await _StoreFailedPublishedMessageAsync("claim-owner-published");
        var claimedPublished = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(m => m.StorageId == published.StorageId)
            .Subject;

        claimedPublished.Lease.Holder.Should().Be(expectedOwner);
        claimedPublished.Lease.State.Should().Be(RowLeaseState.Active);

        var received = await _StoreFailedReceivedMessageAsync("claim-owner-received", "claim-group");
        var claimedReceived = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(m => m.StorageId == received.StorageId)
            .Subject;

        claimedReceived.Lease.Holder.Should().Be(expectedOwner);
        claimedReceived.Lease.State.Should().Be(RowLeaseState.Active);
    }

    [Guarantee("MSG-SHUT-01")]
    [Fact]
    public virtual async Task should_release_only_exact_published_retry_lease_generation()
    {
        var storage = GetStorage();
        var releaseStorage = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        NodeMembership.SetIdentity("graceful-published-owner");
        var stored = await _StoreFailedPublishedMessageAsync("graceful-release-published");
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;
        var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);

        (
            await releaseStorage.ReleasePublishedLeaseAsync(
                identity with
                {
                    Generation = identity.Generation - 1,
                },
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await releaseStorage.ReleasePublishedLeaseAsync(
                identity with
                {
                    Generation = identity.Generation + 1,
                },
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (await releaseStorage.ReleasePublishedLeaseAsync(identity with { Lane = MessageLane.Queue }, AbortToken))
            .Should()
            .BeFalse();
        (await releaseStorage.ReleasePublishedLeaseAsync(identity, AbortToken)).Should().BeTrue();

        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId);
    }

    [Guarantee("MSG-SHUT-01")]
    [Fact]
    public virtual async Task should_keep_another_owners_lease_when_flushing_an_unleased_copy_to_delayed()
    {
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given — node A holds an unleased copy of the row (a committed hand-off), and node B then claims it.
        var storage = GetStorage();
        NodeMembership.SetIdentity("flush-handoff-owner");
        var handOff = await _StoreFailedPublishedMessageAsync("flush-handoff");
        NodeMembership.SetIdentity("flush-claim-owner");
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == handOff.StorageId)
            .Subject;

        // when — A shuts down and flushes the copy it holds while B is mid-send.
        NodeMembership.SetIdentity("flush-handoff-owner");
        await storage.ChangePublishStateToDelayedAsync([handOff], AbortToken);

        // then — B still owns the row, so its lease-fenced success write lands.
        var persisted = await GetPersistedLeaseIdentityAsync(published: true, claimed.StorageId, AbortToken);
        if (persisted is { } lease)
        {
            lease.LeaseState.Should().Be((short)RowLeaseState.Active);
            lease.LeaseGeneration.Should().Be(claimed.Lease.Generation);
            lease.LeaseHolder.Should().Be(claimed.Lease.Holder);
        }

        NodeMembership.SetIdentity("flush-claim-owner");
        (
            await storage.ChangePublishRetryStateAsync(
                claimed,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                originalRetries: claimed.Retries,
                originalInlineAttempts: claimed.InlineAttempts,
                AbortToken
            )
        )
            .Should()
            .BeTrue("a flush of a copy that never held the lease must not take the row from its owner");
    }

    [Fact]
    public virtual async Task should_release_own_lease_when_flushing_a_claimed_row_to_delayed()
    {
        if (!Capabilities.SupportsDelayedScheduling)
        {
            Assert.Skip("Storage does not support delayed scheduling");
        }

        // given — this node claimed the row and still holds that exact lease.
        var storage = GetStorage();
        NodeMembership.SetIdentity("flush-own-owner");
        var stored = await _StoreFailedPublishedMessageAsync("flush-own");
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;

        // a copy recorded on the other lane names a different row identity, so it must not reset this one
        var otherLane = _CopyMessage(claimed);
        otherLane.Lane = MessageLane.Queue;
        await storage.ChangePublishStateToDelayedAsync([otherLane], AbortToken);
        NodeMembership.SetIdentity("flush-own-successor");
        (await storage.LeasePublishAsync(_CopyMessage(stored), TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .BeFalse("a lane mismatch leaves the claim in place");
        NodeMembership.SetIdentity("flush-own-owner");

        // when
        await storage.ChangePublishStateToDelayedAsync([claimed], AbortToken);

        // then — the lease is gone, so another node can take the row at once.
        NodeMembership.SetIdentity("flush-own-successor");
        (await storage.LeasePublishAsync(_CopyMessage(stored), TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .BeTrue("the flush releases the lease this node held");
    }

    [Guarantee("MSG-SHUT-01")]
    [Fact]
    public virtual async Task should_release_only_exact_received_retry_lease_generation()
    {
        var storage = GetStorage();
        var releaseStorage = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        NodeMembership.SetIdentity("graceful-received-owner");
        var stored = await _StoreFailedReceivedMessageAsync("graceful-release-received", "graceful-group");
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;
        var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);

        (
            await releaseStorage.ReleaseReceivedLeaseAsync(
                identity with
                {
                    Generation = identity.Generation - 1,
                },
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await releaseStorage.ReleaseReceivedLeaseAsync(
                identity with
                {
                    Generation = identity.Generation + 1,
                },
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (await releaseStorage.ReleaseReceivedLeaseAsync(identity with { Lane = MessageLane.Queue }, AbortToken))
            .Should()
            .BeFalse();
        (await releaseStorage.ReleaseReceivedLeaseAsync(identity, AbortToken)).Should().BeTrue();

        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId);
    }

    [Guarantee("MSG-CB-04")]
    [Fact]
    public virtual async Task should_atomically_defer_only_exact_live_received_retry_lease_generation()
    {
        var storage = GetStorage();
        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        NodeMembership.SetIdentity("circuit-deferral-owner");
        var stored = await _StoreFailedReceivedMessageAsync("circuit-deferral", "circuit-deferral-group");
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;
        var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);
        var deferDelay = TimeSpan.FromMinutes(5);
        var before = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        before.Should().NotBeNull();

        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity with { StorageId = Guid.NewGuid() }, deferDelay),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity with { Generation = identity.Generation - 1 }, deferDelay),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity with { Generation = identity.Generation + 1 }, deferDelay),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity with { Lane = MessageLane.Queue }, deferDelay),
                AbortToken
            )
        )
            .Should()
            .BeFalse();

        var afterStaleAttempts = await storage
            .GetMonitoringApi()
            .GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        afterStaleAttempts.Should().BeEquivalentTo(before, options => options.Excluding(message => message.Origin));
        afterStaleAttempts!.Content.Should().Be(before!.Content);

        (await deferralStorage.DeferReceivedRetryAsync(new CircuitRetryDeferral(identity, deferDelay), AbortToken))
            .Should()
            .BeTrue();

        var after = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        after.Should().NotBeNull();
        after!
            .Should()
            .BeEquivalentTo(
                before,
                options =>
                    options
                        .Excluding(message => message.NextRetryAt)
                        .Excluding(message => message.Lease)
                        .Excluding(message => message.Origin)
            );
        after.Content.Should().Be(before!.Content);
        after
            .NextRetryAt.Should()
            .BeCloseTo(_Now().Add(deferDelay), TimeSpan.FromSeconds(1), "the store adds the delay to its own clock");
        after.Lease.State.Should().NotBe(RowLeaseState.Active);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(message => message.StorageId == stored.StorageId);
    }

    [Fact]
    public virtual async Task should_atomically_defer_received_retry_lease_with_null_owner()
    {
        var storage = GetStorage();
        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        var stored = await _StoreFailedReceivedMessageAsync("circuit-deferral-null-owner", "null-owner-group");
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;
        var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);

        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity, TimeSpan.FromMinutes(5)),
                AbortToken
            )
        )
            .Should()
            .BeTrue();
    }

    [Guarantee("MSG-CB-04")]
    [Fact]
    public virtual async Task should_not_defer_expired_received_retry_lease()
    {
        var storage = GetStorage();
        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        NodeMembership.SetIdentity("circuit-deferral-expired-owner");
        var stored = await _StoreFailedReceivedMessageAsync("circuit-deferral-expired", "expired-group");
        (await storage.LeaseReceiveAsync(stored, _ShortLease, AbortToken)).Should().BeTrue();
        await _ElapseAsync(_ShortLease * 5);
        var identity = new MessageLeaseIdentity(stored.StorageId, stored.Lease.Generation, stored.Lane);

        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity, TimeSpan.FromMinutes(5)),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
    }

    [Guarantee("MSG-CB-04")]
    [Fact]
    public virtual async Task should_not_defer_terminal_received_retry_lease()
    {
        var storage = GetStorage();
        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        NodeMembership.SetIdentity("circuit-deferral-terminal-owner");
        var stored = await _StoreFailedReceivedMessageAsync("circuit-deferral-terminal", "terminal-group");
        var claimed = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == stored.StorageId)
            .Subject;
        var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);
        (
            await storage.ChangeReceiveStateAsync(
                claimed,
                StatusName.Succeeded,
                retryDelay: null,
                keepLease: true,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();
        var beforeDeferral = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        beforeDeferral.Should().NotBeNull();

        (
            await deferralStorage.DeferReceivedRetryAsync(
                new CircuitRetryDeferral(identity, TimeSpan.FromMinutes(5)),
                AbortToken
            )
        )
            .Should()
            .BeFalse();

        var after = await storage.GetMonitoringApi().GetReceivedMessageAsync(claimed.StorageId, AbortToken);
        after.Should().NotBeNull();
        after!.Should().BeEquivalentTo(beforeDeferral, options => options.Excluding(message => message.Origin));
        after.Content.Should().Be(beforeDeferral!.Content);
    }

    // Batch fairness (issue #808): once a full leading batch is deferred, the next
    // pickup must reach a due healthy row instead of reclaiming the same head rows. Storage has no
    // notion of circuit state, so an earlier-due leading batch stands in for the open-circuit group.
    [Fact]
    public virtual async Task should_reach_healthy_row_after_deferring_a_full_leading_open_batch()
    {
        const int batchSize = 3;
        var storage = CreateStorageWithRetryBatchSize(batchSize);

        if (storage is null)
        {
            Assert.Skip("Storage does not expose a configurable retry-batch test seam");
            return;
        }

        var deferralStorage = storage.Should().BeAssignableTo<ICircuitRetryDeferralStorage>().Subject;
        NodeMembership.SetIdentity("batch-fairness-owner");

        var openRows = new List<MediumMessage>();

        for (var index = 0; index < batchSize; index++)
        {
            var envelope = new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage(),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            };
            var stored = await storage.StoreReceivedMessageAsync(
                $"batch-fairness-open-{index}",
                "batch-fairness-open-group",
                envelope,
                AbortToken
            );
            await storage.ChangeReceiveStateAsync(
                stored,
                StatusName.Failed,
                // Strictly increasing due times, all before the healthy row's: the open group leads the claim order.
                retryDelay: RetryDelay.Exactly(TimeSpan.FromMilliseconds(index)),
                cancellationToken: AbortToken
            );
            openRows.Add(stored);
        }

        var openRowIds = openRows.Select(message => message.StorageId).ToHashSet();

        var healthyEnvelope = new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = CreateMessage(),
            Content = string.Empty,
            Lane = MessageLane.Bus,
        };
        var healthyStored = await storage.StoreReceivedMessageAsync(
            "batch-fairness-healthy",
            "batch-fairness-healthy-group",
            healthyEnvelope,
            AbortToken
        );
        // Due, but sorts after every open-group row under the claim query's ORDER BY NextRetryAt, Id.
        await storage.ChangeReceiveStateAsync(
            healthyStored,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromMilliseconds(batchSize)),
            cancellationToken: AbortToken
        );
        await _ElapseAsync(TimeSpan.FromMilliseconds(100));

        // First pickup: 3 slots for 4 due rows, so the earlier-due open rows fill the claim. The
        // healthy row's absence here is what proves starvation is possible without the fix.
        // Scoped to this test's own rows: a sibling in this collection (PostgreSqlDeduplicationTest)
        // leaves due rows in the collection's database, which can take claim slots. That also rules out an
        // unfiltered HaveCount — this test cannot guarantee its rows win every slot.
        var firstClaim = (
            await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToList();
        var ownedIds = new HashSet<Guid>(openRowIds) { healthyStored.StorageId };
        var ownedFirstClaim = firstClaim.Where(message => ownedIds.Contains(message.StorageId)).ToList();
        ownedFirstClaim.Should().OnlyContain(message => openRowIds.Contains(message.StorageId));
        ownedFirstClaim.Should().NotContain(message => message.StorageId == healthyStored.StorageId);

        foreach (var claimed in firstClaim)
        {
            var identity = new MessageLeaseIdentity(claimed.StorageId, claimed.Lease.Generation, claimed.Lane);
            (
                await deferralStorage.DeferReceivedRetryAsync(
                    new CircuitRetryDeferral(identity, TimeSpan.FromMinutes(10)),
                    AbortToken
                )
            )
                .Should()
                .BeTrue();
        }

        // Second pickup: the deferred rows are now future-due, so the starved healthy row must surface.
        var secondClaim = (
            await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToList();
        secondClaim.Should().ContainSingle(message => message.StorageId == healthyStored.StorageId);
        secondClaim.Should().NotContain(message => openRowIds.Contains(message.StorageId));
    }

    [Fact]
    public virtual async Task should_not_release_terminal_retry_lease_generation()
    {
        var storage = GetStorage();
        var releaseStorage = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        NodeMembership.SetIdentity("graceful-terminal-owner");
        var storedPublished = await _StoreFailedPublishedMessageAsync("graceful-terminal-published");
        var claimedPublished = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == storedPublished.StorageId)
            .Subject;
        var publishedIdentity = new MessageLeaseIdentity(
            claimedPublished.StorageId,
            claimedPublished.Lease.Generation,
            claimedPublished.Lane
        );
        (
            await storage.ChangePublishRetryStateAsync(
                claimedPublished,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                originalRetries: claimedPublished.Retries,
                originalInlineAttempts: claimedPublished.InlineAttempts,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        if (Capabilities.SupportsMonitoringApi)
        {
            var roundTripped = await storage
                .GetMonitoringApi()
                .GetPublishedMessageAsync(claimedPublished.StorageId, AbortToken);
            roundTripped.Should().NotBeNull();
            roundTripped!
                .Lease.State.Should()
                .NotBe(RowLeaseState.Active, "the successful retry transition must clear its lease");
        }

        (await releaseStorage.ReleasePublishedLeaseAsync(publishedIdentity, AbortToken))
            .Should()
            .BeFalse("graceful release must never rewrite a terminal row");

        var storedReceived = await _StoreFailedReceivedMessageAsync(
            "graceful-terminal-received",
            "graceful-terminal-group"
        );
        var claimedReceived = (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == storedReceived.StorageId)
            .Subject;
        var receivedIdentity = new MessageLeaseIdentity(
            claimedReceived.StorageId,
            claimedReceived.Lease.Generation,
            claimedReceived.Lane
        );
        (
            await storage.ChangeReceiveRetryStateAsync(
                claimedReceived,
                StatusName.Succeeded,
                MessageContentWrite.Preserve,
                retryDelay: null,
                keepLease: false,
                originalRetries: claimedReceived.Retries,
                originalInlineAttempts: claimedReceived.InlineAttempts,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        if (Capabilities.SupportsMonitoringApi)
        {
            var roundTripped = await storage
                .GetMonitoringApi()
                .GetReceivedMessageAsync(claimedReceived.StorageId, AbortToken);
            roundTripped.Should().NotBeNull();
            roundTripped!
                .Lease.State.Should()
                .NotBe(RowLeaseState.Active, "the successful retry transition must clear its lease");
        }

        (await releaseStorage.ReleaseReceivedLeaseAsync(receivedIdentity, AbortToken))
            .Should()
            .BeFalse("graceful release must never rewrite a terminal row");

        var storedTerminal = await _StoreFailedPublishedMessageAsync("graceful-terminal-preserved-lease");
        var claimedTerminal = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .ContainSingle(message => message.StorageId == storedTerminal.StorageId)
            .Subject;
        var terminalIdentity = new MessageLeaseIdentity(
            claimedTerminal.StorageId,
            claimedTerminal.Lease.Generation,
            claimedTerminal.Lane
        );
        (
            await storage.ChangePublishStateAsync(
                claimedTerminal,
                StatusName.Succeeded,
                retryDelay: null,
                keepLease: true,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        (await releaseStorage.ReleasePublishedLeaseAsync(terminalIdentity, AbortToken))
            .Should()
            .BeFalse("graceful release must remain fenced by terminal status");
    }

    [Fact]
    public virtual async Task should_batch_release_only_exact_published_retry_lease_generations()
    {
        var storage = GetStorage();
        var releaseStorage = storage.Should().BeAssignableTo<IGracefulLeaseReleaseStorage>().Subject;
        NodeMembership.SetIdentity("graceful-batch-owner");
        var first = await _StoreFailedPublishedMessageAsync("graceful-batch-published-1");
        var second = await _StoreFailedPublishedMessageAsync("graceful-batch-published-2");
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Where(message => message.StorageId == first.StorageId || message.StorageId == second.StorageId)
            .ToArray();
        claimed.Should().HaveCount(2);
        var identities = claimed
            .Select(message => new MessageLeaseIdentity(message.StorageId, message.Lease.Generation, message.Lane))
            .ToArray();

        var released = await releaseStorage.ReleasePublishedLeasesAsync(
            [identities[0] with { Generation = identities[0].Generation - 1 }, .. identities],
            AbortToken
        );

        released.Should().Be(2);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(message => message.StorageId == first.StorageId)
            .And.Contain(message => message.StorageId == second.StorageId);
    }

    [Guarantee("MSG-COORD-03")]
    [Fact]
    public virtual async Task should_not_reclaim_rows_of_live_or_restarted_incarnation()
    {
        var storage = GetStorage();
        // The crashed incarnation (@7) is the dead owner; the restarted incarnation (@8) is live.
        // Reclaiming the dead set must fence the restart: @8's rows stay untouched.
        var deadOwner = NodeMembership.SetIdentity("restart-node", incarnation: 7);
        var oldPublished = await _StoreFailedPublishedMessageAsync("old-incarnation-published");
        (await storage.LeasePublishAsync(oldPublished, _FutureLease(), AbortToken)).Should().BeTrue();
        var oldReceived = await _StoreFailedReceivedMessageAsync("old-incarnation-received", "old-incarnation-group");
        (await storage.LeaseReceiveAsync(oldReceived, _FutureLease(), AbortToken)).Should().BeTrue();

        var liveOwner = NodeMembership.SetIdentity("restart-node", incarnation: 8);
        var livePublished = await _StoreFailedPublishedMessageAsync("live-incarnation-published");
        (await storage.LeasePublishAsync(livePublished, _FutureLease(), AbortToken)).Should().BeTrue();
        var liveReceived = await _StoreFailedReceivedMessageAsync(
            "live-incarnation-received",
            "live-incarnation-group"
        );
        (await storage.LeaseReceiveAsync(liveReceived, _FutureLease(), AbortToken)).Should().BeTrue();

        NodeMembership.OwnerTag(deadOwner).Should().NotBe(NodeMembership.OwnerTag(liveOwner));
        var deadOwners = new[] { NodeMembership.OwnerTag(deadOwner) };

        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        var publishedRetriable = (
            await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
        ).ToList();
        publishedRetriable.Should().Contain(m => m.StorageId == oldPublished.StorageId);
        publishedRetriable.Should().NotContain(m => m.StorageId == livePublished.StorageId);

        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        var receivedRetriable = (
            await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToList();
        receivedRetriable.Should().Contain(m => m.StorageId == oldReceived.StorageId);
        receivedRetriable.Should().NotContain(m => m.StorageId == liveReceived.StorageId);
    }

    [Fact]
    public virtual async Task should_not_reclaim_terminal_rows()
    {
        var storage = GetStorage();
        var deadOwner = NodeMembership.SetIdentity("terminal-dead-owner");
        var published = await _StoreFailedPublishedMessageAsync("terminal-published");
        (await storage.LeasePublishAsync(published, _FutureLease(), AbortToken)).Should().BeTrue();
        (
            await storage.ChangePublishStateAsync(
                published,
                StatusName.Failed,
                retryDelay: null,
                keepLease: true,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        var received = await _StoreFailedReceivedMessageAsync("terminal-received", "terminal-group");
        (await storage.LeaseReceiveAsync(received, _FutureLease(), AbortToken)).Should().BeTrue();
        (
            await storage.ChangeReceiveStateAsync(
                received,
                StatusName.Failed,
                retryDelay: null,
                keepLease: true,
                cancellationToken: AbortToken
            )
        )
            .Should()
            .BeTrue();

        var deadOwners = new[] { NodeMembership.OwnerTag(deadOwner) };

        // A terminal row owned by a dead owner is matched by the owner clause but excluded by the
        // terminal-row guard, so reclaim leaves it alone.
        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken))
            .Should()
            .Be(0);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == published.StorageId);

        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(0);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == received.StorageId);
    }

    [Fact]
    public virtual async Task should_be_inert_when_no_dead_owners_passed()
    {
        var storage = GetStorage();
        var published = await _StoreFailedPublishedMessageAsync("owner-null-published");
        (await storage.LeasePublishAsync(published, _FutureLease(), AbortToken)).Should().BeTrue();
        var received = await _StoreFailedReceivedMessageAsync("owner-null-received", "owner-null-group");
        (await storage.LeaseReceiveAsync(received, _FutureLease(), AbortToken)).Should().BeTrue();

        (await storage.ReclaimDeadPublishedOwnersAsync([], AbortToken)).Should().Be(0);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == published.StorageId);

        (await storage.ReclaimDeadReceivedOwnersAsync([], AbortToken)).Should().Be(0);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == received.StorageId);
    }

    [Fact]
    public virtual async Task should_not_reclaim_rows_with_null_owner()
    {
        var storage = GetStorage();
        // NodeMembership.Identity is null by default — rows get Owner=NULL when leased
        var published = await _StoreFailedPublishedMessageAsync("null-owner-guard-published");
        (await storage.LeasePublishAsync(published, _FutureLease(), AbortToken)).Should().BeTrue();
        var received = await _StoreFailedReceivedMessageAsync("null-owner-guard-received", "null-owner-guard-group");
        (await storage.LeaseReceiveAsync(received, _FutureLease(), AbortToken)).Should().BeTrue();

        // Non-empty list bypasses early-exit guard; WHERE Owner IS NOT NULL must filter null-Owner rows
        (await storage.ReclaimDeadPublishedOwnersAsync(["dead-owner-x"], AbortToken))
            .Should()
            .Be(0);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == published.StorageId);

        (await storage.ReclaimDeadReceivedOwnersAsync(["dead-owner-x"], AbortToken)).Should().Be(0);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .NotContain(m => m.StorageId == received.StorageId);
    }

    [Guarantee("MSG-COORD-02")]
    [Fact]
    public virtual async Task should_reclaim_dead_owner_rows_idempotently()
    {
        var storage = GetStorage();
        var deadOwner = NodeMembership.SetIdentity("idempotent-dead-owner");
        var published = await _StoreFailedPublishedMessageAsync("idempotent-published");
        (await storage.LeasePublishAsync(published, _FutureLease(), AbortToken)).Should().BeTrue();
        var received = await _StoreFailedReceivedMessageAsync("idempotent-received", "idempotent-group");
        (await storage.LeaseReceiveAsync(received, _FutureLease(), AbortToken)).Should().BeTrue();

        var deadOwners = new[] { NodeMembership.OwnerTag(deadOwner) };

        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken)).Should().Be(0);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(m => m.StorageId == published.StorageId);

        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(0);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .Contain(m => m.StorageId == received.StorageId);
    }

    [Fact]
    public virtual async Task should_revoke_dead_owner_rows_with_expired_lease()
    {
        // Reclaim revokes every active generation a dead holder still records, expired or not, so the dead holder's
        // generation is fenced off even when the lease ran out before the reclaim reached it.
        var storage = GetStorage();
        var deadOwner = NodeMembership.SetIdentity("expired-lease-dead-owner");
        var published = await _StoreFailedPublishedMessageAsync("expired-lease-published");
        (await storage.LeasePublishAsync(published, _ShortLease, AbortToken)).Should().BeTrue();
        var received = await _StoreFailedReceivedMessageAsync("expired-lease-received", "expired-lease-group");
        (await storage.LeaseReceiveAsync(received, _ShortLease, AbortToken)).Should().BeTrue();
        await _ElapseAsync(_ShortLease * 5);

        var deadOwners = new[] { NodeMembership.OwnerTag(deadOwner) };

        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);

        // Either way the rows stay retriable through normal pickup.
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken))
            .Should()
            .Contain(m => m.StorageId == published.StorageId);
        (await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken))
            .Should()
            .Contain(m => m.StorageId == received.StorageId);
    }

    [Fact]
    public virtual async Task should_lease_and_reclaim_rows_under_the_longest_owner_tag()
    {
        // The holder column must store the longest tag coordination issues as it is: a shortened or mapped holder
        // would hide which node holds the row and could stop the dead-owner reclaim from matching it.
        var storage = GetStorage();
        NodeMembership.ClusterName = new string('c', CoordinationOptions.ClusterNameMaxLength);
        var deadOwner = NodeMembership.SetIdentity(new string('n', NodeId.MaxLength), long.MaxValue);
        var deadOwners = new[] { NodeMembership.OwnerTag(deadOwner) };
        deadOwners[0].Should().HaveLength(NodeOwnerTag.MaxLength);
        var published = await _StoreFailedPublishedMessageAsync("longest-tag-published");
        var received = await _StoreFailedReceivedMessageAsync("longest-tag-received", "longest-tag-group");

        (await storage.LeasePublishAsync(published, _ShortLease, AbortToken)).Should().BeTrue();
        (await storage.LeaseReceiveAsync(received, _ShortLease, AbortToken)).Should().BeTrue();

        (await storage.ReclaimDeadPublishedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
        (await storage.ReclaimDeadReceivedOwnersAsync(deadOwners, AbortToken)).Should().Be(1);
    }

    [Guarantee("MSG-STORE-02")]
    [Fact]
    public virtual async Task should_handle_concurrent_state_updates_to_same_row()
    {
        // Concurrent CAS / optimistic-concurrency contract: exactly one of N parallel
        // ChangeReceiveStateAsync calls with originalRetries=0 must succeed. The others must
        // return false because Retries no longer equals the original value (or because the row
        // is now terminal). Validates the per-row CAS guard used to prevent inverse-order pickups
        // from overwriting each other's terminal writes.
        var storage = GetStorage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "concurrent-cas",
            "test-group",
            CreateMessage(),
            AbortToken
        );

        // Transition to Failed/NextRetryAt-in-future so the row stays mutable (terminal guard
        // would otherwise reject EVERY call regardless of originalRetries semantics).
        storedMessage.Retries = 0;
        await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(5)),
            cancellationToken: AbortToken
        );

        const int concurrency = 20;
        var bag = new ConcurrentBag<bool>();
        await Task.WhenAll(
            Enumerable
                .Range(0, concurrency)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        var localCopy = new MediumMessage
                        {
                            StorageId = storedMessage.StorageId,
                            Origin = storedMessage.Origin,
                            Content = storedMessage.Content,
                            Lane = MessageLane.Bus,
                            Retries = 1,
                        };
                        var ok = await storage.ChangeReceiveStateAsync(
                            localCopy,
                            StatusName.Failed,
                            retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(10)),
                            originalRetries: 0,
                            cancellationToken: AbortToken
                        );
                        bag.Add(ok);
                    })
                )
        );

        bag.Count(x => x).Should().Be(1, "exactly one concurrent CAS update must win");
        bag.Count(x => !x).Should().Be(concurrency - 1, "all other writers must observe stale Retries");
    }

    [Fact]
    public virtual async Task should_reject_mismatched_original_retries()
    {
        var storage = GetStorage();
        var storedMessage = await storage.StoreReceivedMessageAsync(
            "retry-race",
            "test-group",
            CreateMessage(),
            AbortToken
        );

        storedMessage.Retries = 1;
        var first = await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            originalRetries: 0,
            cancellationToken: AbortToken
        );

        var second = await storage.ChangeReceiveStateAsync(
            storedMessage,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            originalRetries: 0,
            cancellationToken: AbortToken
        );

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    [Guarantee("MSG-LEASE-01")]
    [Fact]
    public virtual async Task should_lease_and_reserve_publish_attempt_in_single_step()
    {
        var storage = GetStorage();
        var message = await storage.StoreMessageAsync("lease-reserve", CreateMessage(), cancellationToken: AbortToken);
        message.InlineAttempts = 1;

        var reserved = await storage.LeasePublishAndReserveAttemptAsync(
            message,
            TimeSpan.FromMinutes(5),
            originalInlineAttempts: 0,
            AbortToken
        );

        reserved.Should().BeTrue();
        message
            .Lease.State.Should()
            .Be(RowLeaseState.Active, "a successful combined write must mirror the lease to the caller");

        // The row is now actively leased: a second combined write must be rejected even with the
        // correct counter token, while the standalone mid-burst reservation under the held lease
        // still succeeds.
        message.InlineAttempts = 2;
        var contended = await storage.LeasePublishAndReserveAttemptAsync(
            message,
            TimeSpan.FromMinutes(5),
            originalInlineAttempts: 1,
            AbortToken
        );
        contended.Should().BeFalse("an actively leased row must not be re-leased mid-burst");

        var midBurst = await storage.ReservePublishAttemptAsync(message, originalInlineAttempts: 1, AbortToken);
        midBurst.Should().BeTrue("the lease owner must still be able to reserve the next inline attempt");
    }

    [Guarantee("MSG-LEASE-01")]
    [Fact]
    public virtual async Task should_reject_lease_and_reserve_with_stale_inline_attempts_token()
    {
        var storage = GetStorage();
        var message = await storage.StoreReceivedMessageAsync(
            "lease-reserve-cas",
            "test-group",
            CreateMessage(),
            AbortToken
        );

        // First combined write takes a short lease that then expires, leaving the row claimable but with the
        // durable InlineAttempts counter at 1.
        message.InlineAttempts = 1;
        var first = await storage.LeaseReceiveAndReserveAttemptAsync(
            message,
            _ShortLease,
            originalInlineAttempts: 0,
            AbortToken
        );
        first.Should().BeTrue();
        await _ElapseAsync(_ShortLease * 5);

        // A contender holding a stale counter view (0) must fail the CAS; the current token (1)
        // must succeed.
        message.InlineAttempts = 2;
        var stale = await storage.LeaseReceiveAndReserveAttemptAsync(
            message,
            TimeSpan.FromMinutes(5),
            originalInlineAttempts: 0,
            AbortToken
        );
        stale.Should().BeFalse("the durable InlineAttempts token moved; a stale view must not re-reserve");

        var current = await storage.LeaseReceiveAndReserveAttemptAsync(
            message,
            TimeSpan.FromMinutes(5),
            originalInlineAttempts: 1,
            AbortToken
        );
        current.Should().BeTrue();
    }

    [Guarantee("MSG-LEASE-01")]
    [Fact]
    public virtual Task should_reject_stale_published_lease_generation_writes()
    {
        return _ShouldRejectStaleLeaseGenerationWritesAsync(received: false);
    }

    [Guarantee("MSG-LEASE-01")]
    [Fact]
    public virtual Task should_reject_stale_received_lease_generation_writes()
    {
        return _ShouldRejectStaleLeaseGenerationWritesAsync(received: true);
    }

    [Fact]
    public virtual Task should_allow_published_fenced_writes_with_fast_application_clock()
    {
        return _ShouldAllowFencedWritesWithFastApplicationClockAsync(received: false);
    }

    [Fact]
    public virtual Task should_allow_received_fenced_writes_with_fast_application_clock()
    {
        return _ShouldAllowFencedWritesWithFastApplicationClockAsync(received: true);
    }

    [Guarantee("MSG-STORE-01")]
    [Fact]
    public virtual async Task should_report_false_when_received_exception_message_is_already_terminal()
    {
        var storage = GetStorage();
        var serializer = GetSerializer();
        var message = CreateMessage();
        var content = serializer.Serialize(message);

        var first = await storage.StoreReceivedExceptionMessageAsync(
            "poisoned",
            "test-group",
            content,
            "first",
            AbortToken
        );
        var second = await storage.StoreReceivedExceptionMessageAsync(
            "poisoned",
            "test-group",
            content,
            "second",
            AbortToken
        );

        first.Should().BeTrue();
        second.Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_keep_received_exception_rows_apart_when_message_ids_differ_by_trailing_space()
    {
        var messageId = $"padded-{Guid.NewGuid():N}";
        const string consumerIdentity = "padded-group";

        var bare = await _StorePoisonAsync(messageId, consumerIdentity);
        var padded = await _StorePoisonAsync(messageId + " ", consumerIdentity);
        var paddedAgain = await _StorePoisonAsync(messageId + " ", consumerIdentity);

        bare.Should().BeTrue();
        padded.Should().BeTrue("a message id that differs only by a trailing space names a different message");
        paddedAgain.Should().BeFalse("a redelivery of the padded message still finds its own terminal row");
    }

    [Fact]
    public virtual async Task should_keep_received_exception_rows_apart_when_consumer_identities_differ_by_trailing_space()
    {
        var messageId = $"padded-consumer-{Guid.NewGuid():N}";
        const string consumerIdentity = "padded-group";

        var bare = await _StorePoisonAsync(messageId, consumerIdentity);
        var padded = await _StorePoisonAsync(messageId, consumerIdentity + " ");
        var paddedAgain = await _StorePoisonAsync(messageId, consumerIdentity + " ");
        var bareAgain = await _StorePoisonAsync(messageId, consumerIdentity);

        bare.Should().BeTrue();
        padded.Should().BeTrue("a consumer identity that differs only by a trailing space names a different consumer");
        paddedAgain.Should().BeFalse("a redelivery to the padded consumer still finds its own terminal row");
        bareAgain.Should().BeFalse("a redelivery to the bare consumer still finds its own terminal row");
    }

    [Fact]
    public virtual async Task should_report_an_admitted_inbox_message_only_for_its_exact_identity()
    {
        var storage = GetStorage();
        var messageId = $"admitted-{Guid.NewGuid():N}";
        var origin = CreateMessage(messageId, "orders.created");
        origin.Headers[Headers.TenantId] = "tenant-a";
        await _AdmitInboxAsync(storage, origin, consumerIdentity: "orders.consumer-a", contractVersion: "v1");

        Task<bool> admitted(string? tenantId, string id, string consumer, MessageLane lane) =>
            storage.IsInboxMessageAdmittedAsync(tenantId, id, "orders.created", consumer, lane, AbortToken).AsTask();

        (await admitted("tenant-a", messageId, "orders.consumer-a", MessageLane.Bus))
            .Should()
            .BeTrue("the lookup ignores the contract version a redelivery cannot supply");
        (await admitted("tenant-a", messageId, "orders.consumer-b", MessageLane.Bus)).Should().BeFalse();
        (await admitted("tenant-a", messageId, "orders.consumer-a", MessageLane.Queue)).Should().BeFalse();
        (await admitted("tenant-b", messageId, "orders.consumer-a", MessageLane.Bus)).Should().BeFalse();
        (await admitted(null, messageId, "orders.consumer-a", MessageLane.Bus)).Should().BeFalse();
        (await admitted("tenant-a", messageId + " ", "orders.consumer-a", MessageLane.Bus))
            .Should()
            .BeFalse("an id that differs only by a trailing space is another message");
        (await admitted("tenant-a", messageId, "orders.consumer-a ", MessageLane.Bus))
            .Should()
            .BeFalse("a consumer identity that differs only by a trailing space is another consumer");
        (await admitted("tenant-a ", messageId, "orders.consumer-a", MessageLane.Bus)).Should().BeFalse();

        // An untenanted admission, the common single-tenant case, matches only an untenanted lookup.
        var untenantedId = $"admitted-untenanted-{Guid.NewGuid():N}";
        await _AdmitInboxAsync(
            storage,
            CreateMessage(untenantedId, "orders.created"),
            consumerIdentity: "orders.consumer-a",
            contractVersion: "v1"
        );
        (await admitted(null, untenantedId, "orders.consumer-a", MessageLane.Bus))
            .Should()
            .BeTrue("an untenanted redelivery of untenanted work is a duplicate");
        (await admitted("tenant-a", untenantedId, "orders.consumer-a", MessageLane.Bus)).Should().BeFalse();
        (
            await storage.IsInboxMessageAdmittedAsync(
                "tenant-a",
                messageId,
                "orders.shipped",
                "orders.consumer-a",
                MessageLane.Bus,
                AbortToken
            )
        )
            .Should()
            .BeFalse("a producer may reuse one id across message names, and another name is another message");
    }

    [Fact]
    public virtual async Task should_not_report_a_non_inbox_received_row_as_admitted()
    {
        var storage = GetStorage();
        var messageId = $"not-admitted-{Guid.NewGuid():N}";
        (await _StorePoisonAsync(messageId, "orders.consumer-a")).Should().BeTrue();

        (
            await storage.IsInboxMessageAdmittedAsync(
                null,
                messageId,
                "poisoned",
                "orders.consumer-a",
                MessageLane.Bus,
                AbortToken
            )
        )
            .Should()
            .BeFalse("a poison row records a delivery that never reached the inbox");
    }

    private async Task<bool> _StorePoisonAsync(string messageId, string consumerIdentity)
    {
        return await GetStorage()
            .StoreReceivedExceptionMessageAsync(
                "poisoned",
                consumerIdentity,
                GetSerializer().Serialize(CreateMessage(messageId)),
                "poison",
                AbortToken
            );
    }

    [Fact]
    public virtual async Task should_handle_concurrent_redelivery_storm_on_same_message_id()
    {
        // Fan-out concurrency test for StoreReceivedExceptionMessageAsync's upsert identity
        // (Version, MessageId, Group). N parallel writers for the SAME message must collapse
        // to exactly one row. The last writer's exceptionInfo must win (the upsert is an
        // unconditional overwrite when the existing row is non-terminal — the terminal-row
        // guard only blocks updates against Succeeded/Failed-NULL rows; the first call here
        // creates a Failed/NULL row, so subsequent storm writes hit the terminal guard and
        // return false. We assert the row-count invariant and that exception info matches one
        // of the contributors — see the comment in the InMemory provider on upsert semantics).
        // Pre-warm the thread pool so a CI box with a low default min-thread count does not
        // starve the workers and produce a false-failure "lock starvation suspected" within the
        // 30s wall-clock budget. Without this, 64 Task.Run callbacks can sit in the global queue
        // for seconds before the threadpool grows.
        ThreadPool.SetMinThreads(
            Math.Max(64, Environment.ProcessorCount * 2),
            Math.Max(64, Environment.ProcessorCount * 2)
        );

        var storage = GetStorage();
        var serializer = GetSerializer();
        var message = CreateMessage($"storm-{Guid.NewGuid():N}");
        var content = serializer.Serialize(message);
        const string consumerIdentity = "storm-group";
        const int concurrency = 64;

        using var startGate = new ManualResetEventSlim(false);
        var results = new ConcurrentBag<bool>();

        var workers = Enumerable
            .Range(0, concurrency)
            .Select(index =>
                Task.Run(async () =>
                {
                    startGate.Wait(AbortToken);
                    var ok = await storage.StoreReceivedExceptionMessageAsync(
                        "redelivery-storm",
                        consumerIdentity,
                        content,
                        $"writer-{index}",
                        AbortToken
                    );
                    results.Add(ok);
                })
            )
            .ToArray();

        // Release every worker at the same instant so the test exercises the contended path,
        // not the trivial sequential one.
        startGate.Set();

        // Hard timeout — if the secondary-index path regresses to an O(N) scan inside an
        // exclusive lock the storm would either deadlock or take orders of magnitude longer
        // than 30 seconds. Failing fast surfaces the regression: a storm that outlives the
        // 30 s bound fails here with a TimeoutException naming it.
        await Task.WhenAll(workers).Bounded();

        // Exactly one writer should report true (the inserter); all others observe the existing
        // terminal-NULL row and return false. The single-row invariant is then verified via a
        // direct identity probe — calling StoreReceivedExceptionMessageAsync again with new
        // exception info must also return false because the row is now terminal.
        results.Count(x => x).Should().Be(1, "exactly one concurrent upsert must insert the row");
        results.Count(x => !x).Should().Be(concurrency - 1, "all losers must observe the existing terminal row");

        var followUp = await storage.StoreReceivedExceptionMessageAsync(
            "redelivery-storm",
            consumerIdentity,
            content,
            "post-storm",
            AbortToken
        );
        followUp.Should().BeFalse("the row is terminal — no further upserts should succeed");
    }

    [Fact]
    public virtual async Task should_handle_concurrent_first_insert_storm_per_consumer_identity()
    {
        // Guards against the duplicate-row bug on the StoreReceivedExceptionMessageAsync path: a
        // SELECT-then-INSERT pattern lets concurrent first-inserts both fall through. Each storm must
        // converge on exactly one row for its (message ID, consumer identity) key without surfacing a raw
        // 23505 sqlstate / 2627 unique-violation, and a second consumer identity receiving the same message
        // ID keeps its own row.
        // Pre-warm the thread pool so a CI box with low default min-threads does not starve the
        // workers and produce a false "lock starvation" timeout.
        ThreadPool.SetMinThreads(
            Math.Max(64, Environment.ProcessorCount * 2),
            Math.Max(64, Environment.ProcessorCount * 2)
        );

        var storage = GetStorage();
        var serializer = GetSerializer();
        const int concurrency = 32;
        var messageId = $"first-insert-storm-{Guid.NewGuid():N}";

        await runFirstInsertStormAsync("billing.invoice-projection");
        await runFirstInsertStormAsync("orders.fulfillment");

        return;

        async Task runFirstInsertStormAsync(string consumerIdentity)
        {
            var message = CreateMessage(messageId);
            var content = serializer.Serialize(message);

            using var startGate = new ManualResetEventSlim(initialState: false);
            var results = new ConcurrentBag<bool>();
            var exceptions = new ConcurrentBag<Exception>();

            var workers = Enumerable
                .Range(0, concurrency)
                .Select(index =>
                    Task.Run(async () =>
                    {
                        try
                        {
                            startGate.Wait(AbortToken);
                            var ok = await storage.StoreReceivedExceptionMessageAsync(
                                "first-insert-storm",
                                consumerIdentity,
                                content,
                                $"writer-{index}",
                                AbortToken
                            );
                            results.Add(ok);
                        }
                        catch (Exception ex)
                        {
                            exceptions.Add(ex);
                        }
                    })
                )
                .ToArray();

            startGate.Set();

            // A storm that outlives the 30 s bound fails with a TimeoutException naming it: lock starvation or a
            // deadlock is suspected.
            await Task.WhenAll(workers).Bounded();

            exceptions
                .Should()
                .BeEmpty(
                    $"no concurrent insert should surface a unique-violation or sqlstate 23505 to the caller (consumer={consumerIdentity})"
                );
            results
                .Count(x => x)
                .Should()
                .Be(1, $"exactly one writer must insert the row (consumer={consumerIdentity})");
            results
                .Count(x => !x)
                .Should()
                .Be(
                    concurrency - 1,
                    $"all losing writers must observe the existing terminal row (consumer={consumerIdentity})"
                );

            var rowCount = await CountReceivedMessagesByIdentityAsync(messageId, consumerIdentity, AbortToken);
            rowCount
                .Should()
                .Be(
                    1,
                    $"the concurrent storm must converge to exactly one persisted row (consumer={consumerIdentity})"
                );
        }
    }

    [Fact]
    public virtual async Task should_handle_concurrent_store_received_message_with_same_identity()
    {
        // StoreReceivedMessageAsync (the non-exception path) must also serialize
        // through the same identity check that StoreReceivedExceptionMessageAsync uses. Previously
        // the InMemory provider's non-exception path performed an unconditional insert + index
        // overwrite, so two concurrent calls with the same (Version, MessageId, ConsumerIdentity) produced
        // duplicate rows that both showed up in GetReceivedMessagesOfNeedRetryAsync — running the
        // consume executor twice. The SQL providers enforce uniqueness via the DB constraint;
        // this test exercises the InMemory parity path as well as the PG/SqlServer DB paths.
        ThreadPool.SetMinThreads(
            Math.Max(64, Environment.ProcessorCount * 2),
            Math.Max(64, Environment.ProcessorCount * 2)
        );

        var storage = GetStorage();
        const int concurrency = 32;

        var messageId = $"store-received-storm-{Guid.NewGuid():N}";

        await runStoreReceivedStormAsync("billing.invoice-projection");
        await runStoreReceivedStormAsync("orders.fulfillment");

        return;

        async Task runStoreReceivedStormAsync(string consumerIdentity)
        {
            var sharedMessage = CreateMessage(messageId);

            using var startGate = new ManualResetEventSlim(initialState: false);
            var exceptions = new ConcurrentBag<Exception>();

            var workers = Enumerable
                .Range(0, concurrency)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        try
                        {
                            startGate.Wait(AbortToken);
                            await storage.StoreReceivedMessageAsync(
                                "store-received-storm",
                                consumerIdentity,
                                sharedMessage,
                                AbortToken
                            );
                        }
                        catch (Exception ex)
                        {
                            exceptions.Add(ex);
                        }
                    })
                )
                .ToArray();

            startGate.Set();

            // A storm that outlives the 30 s bound fails with a TimeoutException naming it: lock starvation or a
            // deadlock is suspected.
            await Task.WhenAll(workers).Bounded();

            exceptions
                .Should()
                .BeEmpty(
                    $"no concurrent insert should surface a unique-violation or sqlstate 23505 to the caller (consumer={consumerIdentity})"
                );

            var rowCount = await CountReceivedMessagesByIdentityAsync(messageId, consumerIdentity, AbortToken);
            rowCount
                .Should()
                .Be(
                    1,
                    $"the concurrent storm must converge to exactly one persisted row (consumer={consumerIdentity})"
                );
        }
    }

    [Guarantee("MSG-RETRY-07")]
    [Fact]
    public virtual async Task should_respect_initial_dispatch_grace()
    {
        // #10 — parity test for the InitialDispatchGrace exclusion contract. Providers that
        // expose a controllable TimeProvider exercise the WHERE-predicate boundary; providers
        // backed by TimeProvider.System (or by a DB-side time function) skip until they grow a
        // fixture-level clock injection seam.
        if (!SupportsControllableClock)
        {
            Assert.Skip(
                "Provider does not expose a controllable TimeProvider — initial-dispatch-grace boundary requires FakeTimeProvider."
            );
        }

        var fakeClock = TimeProvider as Microsoft.Extensions.Time.Testing.FakeTimeProvider;
        if (fakeClock is null)
        {
            Assert.Skip("TimeProvider override is not a FakeTimeProvider — cannot advance the clock for this test.");
        }

        // given — fresh published row carries NextRetryAt = Added + InitialDispatchGrace
        // (default 30s). Polling immediately must exclude it.
        var storage = GetStorage();
        var stored = await storage.StoreMessageAsync("grace-base", CreateMessage(), cancellationToken: AbortToken);

        var beforeGrace = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();
        beforeGrace
            .Should()
            .NotContain(
                m => m.StorageId == stored.StorageId,
                "freshly-stored rows must be excluded during the initial dispatch grace window"
            );

        // when — advance past the grace window.
        fakeClock!.Advance(TimeSpan.FromMinutes(2));

        // then — the row is now eligible for pickup.
        var afterGrace = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();
        afterGrace
            .Should()
            .Contain(
                m => m.StorageId == stored.StorageId,
                "after the grace window elapses the persisted retry processor must pick the row up"
            );
    }

    [Guarantee("MSG-RETRY-03")]
    [Fact]
    public virtual async Task should_claim_published_rows_past_max_persisted_retries_and_leave_received_uncapped()
    {
        // given — the fixtures set MaxPersistedRetries = 4. A published row at the cap still gets its last attempt, and
        // a row past it (the cap was lowered after the row was scheduled) must still be claimed: the sender ends it as
        // exhausted, so a claim filter on Retries would strand it forever, never exhausted and never purged.
        var storage = GetStorage();

        var atLimit = await storage.StoreMessageAsync(
            "max-retries-test-pub",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        atLimit.Retries = 4;
        await storage.ChangePublishStateAsync(
            atLimit,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        var aboveLimit = await storage.StoreMessageAsync(
            "above-retries-test-pub",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        aboveLimit.Retries = 6;
        await storage.ChangePublishStateAsync(
            aboveLimit,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        // when
        var retriable = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).ToList();

        // then
        retriable.Should().Contain(m => m.StorageId == atLimit.StorageId);
        retriable
            .Should()
            .Contain(
                m => m.StorageId == aboveLimit.StorageId && m.Retries == 6,
                "a published row past the cap is claimed so the sender can end it"
            );

        // A received row's budget is its consumer's failure policy, which only the executor knows: the claim must not
        // clip it at the publish cap, so a consumer with 20 delayed retries is still picked up for retry 16 and beyond.
        // Each scenario uses a distinct message (and therefore a distinct MessageId) so the (MessageId, Group) upsert
        // identity on the received table does not collapse the cases into a single row.
        var aboveCapReceived = new List<MediumMessage>();
        foreach (var retries in new[] { 5, 16, 20 })
        {
            var received = await storage.StoreReceivedMessageAsync(
                $"uncapped-retries-test-recv-{retries}",
                "group",
                CreateMessage(),
                AbortToken
            );
            received.Retries = retries;
            await storage.ChangeReceiveStateAsync(
                received,
                StatusName.Failed,
                retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                cancellationToken: AbortToken
            );
            aboveCapReceived.Add(received);
        }

        var retriableReceived = (
            await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToList();
        retriableReceived
            .Select(m => m.StorageId)
            .Should()
            .Contain(aboveCapReceived.Select(m => m.StorageId), "received pickup carries no global retry cap");
    }

    [Fact]
    public virtual async Task should_return_stored_status_when_monitoring_reads_a_published_message()
    {
        // given — the sender reads the status back to tell a terminal row from a live one whose lease it lost
        var storage = GetStorage();
        var live = await storage.StoreMessageAsync("status-live-pub", CreateMessage(), cancellationToken: AbortToken);
        var terminal = await storage.StoreMessageAsync(
            "status-terminal-pub",
            CreateMessage(),
            cancellationToken: AbortToken
        );
        await storage.ChangePublishStateAsync(terminal, StatusName.Failed, cancellationToken: AbortToken);

        // when
        var monitoring = storage.GetMonitoringApi();
        var liveRow = await monitoring.GetPublishedMessageAsync(live.StorageId, AbortToken);
        var terminalRow = await monitoring.GetPublishedMessageAsync(terminal.StorageId, AbortToken);

        // then
        liveRow.Should().NotBeNull();
        liveRow!.StatusName.Should().Be(StatusName.Scheduled);
        terminalRow.Should().NotBeNull();
        terminalRow!.StatusName.Should().Be(StatusName.Failed);
        terminalRow.NextRetryAt.Should().BeNull();

        // and the received-side read carries the status the same way
        var received = await storage.StoreReceivedMessageAsync(
            "status-received",
            "status-group",
            CreateMessage(),
            AbortToken
        );
        await storage.ChangeReceiveStateAsync(received, StatusName.Succeeded, cancellationToken: AbortToken);
        var receivedRow = await monitoring.GetReceivedMessageAsync(received.StorageId, AbortToken);
        receivedRow.Should().NotBeNull();
        receivedRow!.StatusName.Should().Be(StatusName.Succeeded);
    }

    private async Task<MediumMessage> _StoreFailedPublishedMessageAsync(string name)
    {
        var storage = GetStorage();
        var stored = await storage.StoreMessageAsync(name, CreateMessage(), cancellationToken: AbortToken);

        await storage.ChangePublishStateAsync(
            stored,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        return stored;
    }

    private async Task _ShouldPreserveUnsupportedLaneWithoutStarvingRetryAsync(bool published)
    {
        const short unsupportedLane = 99;
        var storage = GetStorage();
        var now = _Now();
        var invalidId = await SeedUnsupportedLaneRetryRowAsync(
            storage,
            published,
            unsupportedLane,
            now.AddMinutes(-2),
            AbortToken
        );
        if (invalidId is null)
        {
            Assert.Skip("Storage does not expose an authoritative raw retry-row test seam");
            return;
        }

        async Task<MediumMessage> storeHealthyAsync(MessageLane lane)
        {
            var envelope = new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = CreateMessage($"healthy-{published}-{lane}-{Guid.NewGuid():N}"),
                Content = string.Empty,
                Lane = lane,
            };
            var stored = published
                ? await storage.StoreMessageAsync(
                    $"unsupported-lane-published-{lane}",
                    envelope,
                    cancellationToken: AbortToken
                )
                : await storage.StoreReceivedMessageAsync(
                    $"unsupported-lane-received-{lane}",
                    $"unsupported-lane-group-{lane}",
                    envelope,
                    AbortToken
                );

            if (published)
            {
                await storage.ChangePublishStateAsync(
                    stored,
                    StatusName.Failed,
                    retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                    cancellationToken: AbortToken
                );
            }
            else
            {
                await storage.ChangeReceiveStateAsync(
                    stored,
                    StatusName.Failed,
                    retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                    cancellationToken: AbortToken
                );
            }

            return stored;
        }

        var stateBeforeClaim = await GetPersistedPoisonRetryStateAsync(storage, published, invalidId.Value, AbortToken);
        stateBeforeClaim.Should().NotBeNull();

        var busMessage = await storeHealthyAsync(MessageLane.Bus);
        var queueMessage = await storeHealthyAsync(MessageLane.Queue);

        var busClaim = (
            published
                ? await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)
                : await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Bus, null, AbortToken)
        ).ToList();

        busClaim.Should().ContainSingle(message => message.StorageId == busMessage.StorageId);
        busClaim.Should().NotContain(message => message.StorageId == queueMessage.StorageId);
        busClaim.Should().NotContain(message => message.StorageId == invalidId.Value);

        var stateAfterBusClaim = await GetPersistedPoisonRetryStateAsync(
            storage,
            published,
            invalidId.Value,
            AbortToken
        );
        stateAfterBusClaim.Should().Be(stateBeforeClaim);

        var unknownPage = await storage
            .GetMonitoringApi()
            .GetUnknownLaneMessagesAsync(
                new UnknownLaneMessageQuery
                {
                    MessageType = published ? MessageType.Publish : MessageType.Subscribe,
                    CurrentPage = 0,
                    PageSize = 500,
                },
                AbortToken
            );
        unknownPage.Index.Should().Be(0);
        unknownPage.Size.Should().Be(200);
        unknownPage.Items.Should().ContainSingle();
        var unknownView = unknownPage.Items.Single();
        unknownView.StorageId.Should().Be(invalidId.Value);
        unknownView.MessageType.Should().Be(published ? MessageType.Publish : MessageType.Subscribe);
        unknownView.RawLane.Should().Be(unsupportedLane);

        var queueClaim = (
            published
                ? await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Queue, AbortToken)
                : await storage.GetReceivedMessagesOfNeedRetryAsync(MessageLane.Queue, null, AbortToken)
        ).ToList();
        queueClaim.Should().ContainSingle(message => message.StorageId == queueMessage.StorageId);
        queueClaim.Should().NotContain(message => message.StorageId == invalidId.Value);

        var stateAfterQueueClaim = await GetPersistedPoisonRetryStateAsync(
            storage,
            published,
            invalidId.Value,
            AbortToken
        );
        stateAfterQueueClaim.Should().Be(stateBeforeClaim);
    }

    private async Task _ShouldClaimRetryMessagesByLaneAsync(bool published)
    {
        const int batchSize = 2;
        var storage = CreateStorageWithRetryBatchSize(batchSize);
        if (storage is null)
        {
            Assert.Skip("Storage does not expose a configurable retry-batch test seam");
            return;
        }

        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            for (var index = 0; index < batchSize + 1; index++)
            {
                var envelope = new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = CreateMessage(),
                    Content = string.Empty,
                    Lane = lane,
                };
                var stored = published
                    ? await storage.StoreMessageAsync(
                        $"lane-batch-published-{lane}-{index}",
                        envelope,
                        cancellationToken: AbortToken
                    )
                    : await storage.StoreReceivedMessageAsync(
                        $"lane-batch-received-{lane}-{index}",
                        $"lane-batch-group-{lane}-{index}",
                        envelope,
                        AbortToken
                    );

                if (published)
                {
                    await storage.ChangePublishStateAsync(
                        stored,
                        StatusName.Failed,
                        retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                        cancellationToken: AbortToken
                    );
                }
                else
                {
                    await storage.ChangeReceiveStateAsync(
                        stored,
                        StatusName.Failed,
                        retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
                        cancellationToken: AbortToken
                    );
                }
            }
        }

        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var firstClaim = (
                published
                    ? await storage.GetPublishedMessagesOfNeedRetryAsync(lane, AbortToken)
                    : await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken)
            ).ToList();

            firstClaim.Should().HaveCount(batchSize);
            firstClaim.Should().OnlyContain(message => (short)message.Lane == (short)lane);
        }

        foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
        {
            var secondClaim = (
                published
                    ? await storage.GetPublishedMessagesOfNeedRetryAsync(lane, AbortToken)
                    : await storage.GetReceivedMessagesOfNeedRetryAsync(lane, null, AbortToken)
            ).ToList();

            ((short)secondClaim.Should().ContainSingle().Which.Lane).Should().Be((short)lane);
        }
    }

    private async Task<MediumMessage> _StoreFailedReceivedMessageAsync(string name, string consumerIdentity)
    {
        var storage = GetStorage();
        var stored = await storage.StoreReceivedMessageAsync(name, consumerIdentity, CreateMessage(), AbortToken);

        await storage.ChangeReceiveStateAsync(
            stored,
            StatusName.Failed,
            retryDelay: RetryDelay.Exactly(TimeSpan.Zero),
            cancellationToken: AbortToken
        );

        return stored;
    }

    private async Task _ShouldRejectStaleLeaseGenerationWritesAsync(bool received)
    {
        var storage = GetStorage();
        var stale = received
            ? await _StoreFailedReceivedMessageAsync("stale-generation-received", "stale-generation-group")
            : await _StoreFailedPublishedMessageAsync("stale-generation-published");

        NodeMembership.SetIdentity("stale-generation-owner-a");
        var leaseA = received
            ? await storage.LeaseReceiveAsync(stale, _ShortLease, AbortToken)
            : await storage.LeasePublishAsync(stale, _ShortLease, AbortToken);
        leaseA.Should().BeTrue();
        await _ElapseAsync(_ShortLease * 5);

        var successor = _CopyMessage(stale);
        NodeMembership.SetIdentity("stale-generation-owner-b");
        var leaseB = received
            ? await storage.LeaseReceiveAsync(successor, TimeSpan.FromMinutes(5), AbortToken)
            : await storage.LeasePublishAsync(successor, TimeSpan.FromMinutes(5), AbortToken);
        leaseB.Should().BeTrue();
        successor.Lease.Generation.Should().BeGreaterThan(stale.Lease.Generation);

        stale.InlineAttempts = 1;
        var reserved = received
            ? await storage.ReserveReceiveAttemptAsync(stale, originalInlineAttempts: 0, AbortToken)
            : await storage.ReservePublishAttemptAsync(stale, originalInlineAttempts: 0, AbortToken);
        reserved.Should().BeFalse("a prior lease generation must not reserve under its successor's lease");

        foreach (
            var (state, retryDelay) in new[]
            {
                (StatusName.Succeeded, (RetryDelay?)null),
                (StatusName.Failed, (RetryDelay?)null),
                (StatusName.Failed, RetryDelay.Exactly(TimeSpan.FromMinutes(1))),
            }
        )
        {
            // Refresh mirrors the production failure paths these fencing scenarios model, and exercises the
            // wider SQL variant that also carries the Content assignment.
            var changed = received
                ? await storage.ChangeReceiveRetryStateAsync(
                    stale,
                    state,
                    MessageContentWrite.Refresh,
                    retryDelay,
                    keepLease: false,
                    originalRetries: 0,
                    originalInlineAttempts: 0,
                    AbortToken
                )
                : await storage.ChangePublishRetryStateAsync(
                    stale,
                    state,
                    MessageContentWrite.Refresh,
                    retryDelay,
                    keepLease: false,
                    originalRetries: 0,
                    originalInlineAttempts: 0,
                    AbortToken
                );

            changed.Should().BeFalse("a prior lease generation must not write after successor acquisition");
        }
    }

    private async Task _ShouldAllowFencedWritesWithFastApplicationClockAsync(bool received)
    {
        var storage = _CreateRelationalClockSkewStorage();
        var message = received
            ? await storage.StoreReceivedMessageAsync(
                "fast-clock-fenced-received",
                "fast-clock-fenced-group",
                CreateMessage(),
                AbortToken
            )
            : await storage.StoreMessageAsync(
                "fast-clock-fenced-published",
                CreateMessage(),
                cancellationToken: AbortToken
            );

        NodeMembership.SetIdentity("fast-clock-fenced-owner");
        var leased = received
            ? await storage.LeaseReceiveAsync(message, TimeSpan.FromMinutes(5), AbortToken)
            : await storage.LeasePublishAsync(message, TimeSpan.FromMinutes(5), AbortToken);
        leased.Should().BeTrue();

        message.InlineAttempts = 1;
        var reserved = received
            ? await storage.ReserveReceiveAttemptAsync(message, originalInlineAttempts: 0, AbortToken)
            : await storage.ReservePublishAttemptAsync(message, originalInlineAttempts: 0, AbortToken);
        reserved.Should().BeTrue("the active database-clock lease must accept its owner's reservation");

        message.Retries = 1;
        var changed = received
            ? await storage.ChangeReceiveRetryStateAsync(
                message,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(1)),
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 1,
                AbortToken
            )
            : await storage.ChangePublishRetryStateAsync(
                message,
                StatusName.Failed,
                MessageContentWrite.Refresh,
                retryDelay: RetryDelay.Exactly(TimeSpan.FromMinutes(1)),
                keepLease: false,
                originalRetries: 0,
                originalInlineAttempts: 1,
                AbortToken
            );
        changed.Should().BeTrue("application clock skew must not reject the active owner's fenced state write");
    }

    private static MediumMessage _CopyMessage(MediumMessage message)
    {
        return new()
        {
            StorageId = message.StorageId,
            Origin = message.Origin,
            Content = message.Content,
            Lane = message.Lane,
            Added = message.Added,
            ExpiresAt = message.ExpiresAt,
            NextRetryAt = message.NextRetryAt,
            Lease = message.Lease,
            Retries = message.Retries,
            InlineAttempts = message.InlineAttempts,
            ExceptionInfo = message.ExceptionInfo,
        };
    }

    /// <summary>Lets <paramref name="elapsed"/> pass on the storage's clock: advances a fake clock, or waits out a real one.</summary>
    private async Task _ElapseAsync(TimeSpan elapsed)
    {
        if (TimeProvider is Microsoft.Extensions.Time.Testing.FakeTimeProvider fakeClock)
        {
            fakeClock.Advance(elapsed);
            return;
        }

        await Task.Delay(elapsed, AbortToken);
    }

    private DateTimeOffset _Now()
    {
        return TimeProvider.GetUtcNow();
    }

    /// <summary>Lease duration long enough that the lease stays live for the whole test.</summary>
    private static TimeSpan _FutureLease()
    {
        return TimeSpan.FromHours(1);
    }

    private DateTimeOffset _FutureLeaseUntil()
    {
        return _Now().Add(_FutureLease());
    }

    private IDataStorage _CreateRelationalClockSkewStorage()
    {
        var storage = CreateStorageWithTimeProvider(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1))
        );
        if (storage is null)
        {
            Assert.Skip("Storage does not expose a relational clock-skew test seam");
        }

        return storage;
    }

    private (
        IDataStorage Storage,
        Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock
    ) _CreateRelationalSchedulingClockStorage()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(-1));
        var storage = CreateStorageWithTimeProvider(clock);
        if (storage is null)
        {
            Assert.Skip("Storage does not expose a relational scheduling-clock test seam");
        }

        return (storage, clock);
    }
}
