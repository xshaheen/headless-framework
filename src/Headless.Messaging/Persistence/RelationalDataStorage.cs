// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Persistence;

/// <summary>
/// The one relational messaging storage: the outbox, inbox, retry, delayed-dispatch, retention, and operator paths for
/// every relational engine, written once over <see cref="ISqlDialect" />. A provider package supplies the dialect and
/// its connection through <see cref="RelationalMessagingStorage" />, and its schema contribution creates the tables
/// <see cref="MessagingTables" /> names.
/// </summary>
/// <remarks>
/// Every time-based decision reads the database clock inside the statement that decides, never the application clock,
/// so replicas whose clocks disagree still agree on when a row falls due and when a lease ends.
/// </remarks>
internal sealed partial class RelationalDataStorage
    : IDataStorage,
        IDelayedMessageClaimStorage,
        IGracefulLeaseReleaseStorage,
        ICircuitRetryDeferralStorage,
        IKeyParkingStorage,
        ITransactionalInboxStorage,
        IInboxOperationsApi,
        IScheduledDeliveryOperationsApi,
        IDeliveryCoordinationResolver,
        IRelationalOutboxStorage,
        IMessageRevocationStorage,
        IBatchPublishedMessageStore
{
    /// <summary>
    /// Delayed messages due within this window are claimed ahead of time for scheduling. The delayed-message poll must
    /// run at least this often, or a message can come due between two polls without having been claimed.
    /// </summary>
    internal static readonly TimeSpan DelayedMessageLookahead = TimeSpan.FromMinutes(2);

    /// <summary>Queued messages older than this are claimed again, in case their dispatch was lost.</summary>
    private static readonly TimeSpan _QueuedMessageLookback = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A command never carries more parameters than this, under SQL Server's limit of 2,100 per request, so a batch of
    /// per-row predicates is sized from the parameters each row needs.
    /// </summary>
    private const int _MaxCommandParameters = 2000;

    private const int _LeaseReleaseBatchSize = 400;

    /// <summary>The length SQL Server binds for an unbounded text parameter (<c>nvarchar(max)</c>).</summary>
    private const int _Unbounded = -1;

    private const int _NameMaxLength = MessageContractRules.MessageNameMaxLength;
    private const int _VersionMaxLength = 20;
    private const int _StatusMaxLength = 50;

    private static readonly SqlColumnType _ContentType = SqlColumnType.Text(_Unbounded);
    private static readonly SqlColumnType _NameType = SqlColumnType.Text(_NameMaxLength);
    private static readonly SqlColumnType _MessageIdType = SqlColumnType.KeyText(_NameMaxLength);

    private static readonly SqlColumnType _IdentityType = SqlColumnType.KeyText(_NameMaxLength);

    // Binary comparison, so a lookup tells C-42, c-42 and c-42<space> apart.
    private static readonly SqlColumnType _CorrelationType = SqlColumnType.KeyText(StoredCorrelation.MaxLength);

    // A sequence key is a lowercase hex SHA-256, so its width is fixed and its comparison ordinal.
    private static readonly SqlColumnType _SequenceKeyType = SqlColumnType.KeyText(64);
    private static readonly SqlColumnType _StatusType = SqlColumnType.Text(_StatusMaxLength);
    private static readonly SqlColumnType _FingerprintType = SqlColumnType.Text(MessagingFailureFingerprints.MaxLength);

    private static readonly SqlColumnType _TransportType = SqlColumnType.Text(
        MessagingSetupBuilder.TransportNameMaxLength
    );

    private readonly RelationalMessagingStorage _storage;
    private readonly ISqlDialect _dialect;
    private readonly MessagingTables _t;
    private readonly IOptions<MessagingOptions> _messagingOptions;
    private readonly IMessageSerializer _serializer;
    private readonly IGuidGenerator _guidGenerator;
    private readonly TimeProvider _timeProvider;
    private readonly INodeMembership _nodeMembership;
    private readonly ILogger _logger;
    private readonly string _publishedTable;
    private readonly string _receivedTable;
    private readonly bool _holdsReceived;
    private readonly string _terminalGuard;
    private readonly string _terminalGuardWithRetries;
    private readonly MessagingMetrics _metrics;
    private readonly string _nextRetryAtAssignment;

    // The hot-path statements depend only on the dialect and table names, so they are rendered once here instead of
    // on every state change, publish, and receive.
    private readonly SqlKeyColumn[] _idKey;
    private readonly ChangeStateSql[] _changeStateSql;
    private readonly string _storePublishedSql;
    private readonly ReceivedStoreSql[] _storeReceivedSql;
    private readonly ReceivedStoreSql _storeDeliverySql;
    private readonly string[] _reserveAttemptCondition;
    private readonly string[] _releaseLeaseCondition;
    private readonly string[] _leaseSql;
    private readonly string _deferReceivedRetrySet;
    private readonly string _deferReceivedDispatchSql;
    private readonly string _sequenceRowSql;
    private readonly string _sequenceBlockSql;
    private readonly string _sequenceLockSql;
    private readonly string _parkReceivedSql;
    private readonly string[] _missingSubscriptionCondition;
    private readonly string[] _inboxRoutabilitySet;
    private readonly string _inboxRoutabilityCondition;
    private readonly string[] _leaseAndDueReturning;
    private readonly string _admitInboxSql;
    private readonly string _readInboxGenerationSql;
    private readonly string _readOtherInboxGenerationSql;
    private readonly BatchReceiveSql _batchReceiveSql;

    internal string ClaimDelayedSqlForTest { get; }

    internal string ClaimStaleQueuedSqlForTest { get; }

    public RelationalDataStorage(
        RelationalMessagingStorage storage,
        IOptions<MessagingOptions> messagingOptions,
        IOptions<MessagingStorageOptions> storageOptions,
        IStorageTableNames tableNames,
        IMessageSerializer serializer,
        IGuidGenerator guidGenerator,
        TimeProvider timeProvider,
        INodeMembership nodeMembership,
        ILogger<RelationalDataStorage> logger,
        bool holdsReceived = true,
        MessagingMetrics? metrics = null
    )
    {
        _metrics = metrics ?? MessagingMetrics.Default;
        _storage = Argument.IsNotNull(storage);
        _dialect = storage.Dialect;
        _t = MessagingTables.For(_dialect, Argument.IsNotNull(storageOptions), storage.LeaseHolderMaxLength);
        _messagingOptions = Argument.IsNotNull(messagingOptions);
        Argument.IsNotNull(tableNames);
        _serializer = Argument.IsNotNull(serializer);
        _guidGenerator = Argument.IsNotNull(guidGenerator);
        _timeProvider = Argument.IsNotNull(timeProvider);
        _nodeMembership = Argument.IsNotNull(nodeMembership);
        _logger = Argument.IsNotNull(logger);
        _publishedTable = tableNames.GetPublishedTableName();
        _receivedTable = tableNames.GetReceivedTableName();
        _holdsReceived = holdsReceived;

        // A row that is Succeeded or Failed with no retry pending is permanently done: no transition may rewrite it.
        // A Failed row that still has a NextRetryAt is persisted for retry and stays mutable, so the retry processor
        // can rewrite it on its next pickup.
        _terminalGuard =
            $"NOT ({_t.StatusName} IN ('{nameof(StatusName.Succeeded)}','{nameof(StatusName.Failed)}') AND {_t.NextRetryAt} IS NULL)";
        _terminalGuardWithRetries =
            $"{_terminalGuard} AND (@OriginalRetries IS NULL OR {_t.Retries}=@OriginalRetries) AND (@OriginalInlineAttempts IS NULL OR {_t.InlineAttempts}=@OriginalInlineAttempts)";

        // Cleared without a retry delay, otherwise the delay past the database clock, keeping a later stored due time
        // when the delay asks to. The database clock is the one retry pickup compares against, so an application
        // clock skewed from it cannot fire the retry early or late.
        var delayed = _dialect.ShiftByDuration(SqlDialectTokens.Now, "RetryDelay");
        _nextRetryAtAssignment =
            $"CASE WHEN @HasRetryDelay = {_t.True} THEN CASE WHEN @KeepsLaterDue = {_t.True} AND {_t.NextRetryAt} > {delayed} THEN {_t.NextRetryAt} ELSE {delayed} END END";

        _idKey = [new(_t.Id, "Id")];
        _changeStateSql =
        [
            _RenderChangeState(received: false, refreshContent: false),
            _RenderChangeState(received: false, refreshContent: true),
            _RenderChangeState(received: true, refreshContent: false),
            _RenderChangeState(received: true, refreshContent: true),
        ];
        _storePublishedSql = _RenderStorePublished();
        _storeReceivedSql =
        [
            _RenderStoreReceived(hasExpiry: false, hasDue: false),
            _RenderStoreReceived(hasExpiry: false, hasDue: true),
            _RenderStoreReceived(hasExpiry: true, hasDue: false),
            _RenderStoreReceived(hasExpiry: true, hasDue: true),
        ];
        _storeDeliverySql = _RenderStoreReceived(hasExpiry: false, hasDue: true, delivery: true);
        _reserveAttemptCondition =
        [
            _RenderReserveAttemptCondition(received: false),
            _RenderReserveAttemptCondition(received: true),
        ];
        _releaseLeaseCondition =
        [
            _RenderReleaseLeaseCondition(received: false),
            _RenderReleaseLeaseCondition(received: true),
        ];
        _leaseSql =
        [
            _RenderLease(received: false, reserve: false),
            _RenderLease(received: false, reserve: true),
            _RenderLease(received: true, reserve: false),
            _RenderLease(received: true, reserve: true),
        ];
        _deferReceivedRetrySet =
            $"{_t.NextRetryAt}={_dialect.ShiftByDuration(SqlDialectTokens.Now, "RetryDelay")}, {_t.StampChange}";

        // One statement, so the due time moves only while no attempt holds the row: a claim that leased it first makes
        // this a no-op, and a claim that runs after it sees the new due time.
        _deferReceivedDispatchSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_receivedTable} SET {_deferReceivedRetrySet} WHERE {_t.Id}=@Id AND NOT ({_t.LeaseState} = {_t.ActiveLease} AND {_t.LeaseExpiresAt} > {SqlDialectTokens.Now}) AND {_terminalGuard} AND {_t.Retries}=@Retries AND {_t.InlineAttempts}=@InlineAttempts;"
            )
        );
        // Keyed admission and sequence-block reads share a transaction-scoped lock per (version, consumer, key), so
        // admission order matches commit order and no reader can skip an uncommitted earlier row. The block query
        // returns the blocker's due time beside the same database-clock reading, so the hold wait is computed purely
        // on the store's clock.
        _sequenceRowSql =
            $"SELECT {_t.Version}, {_t.ConsumerIdentity}, {_t.SequenceKey}, COALESCE({_t.SequencePosition}, {_t.SequenceNo}) FROM {_receivedTable} WHERE {_t.Id} = @Id;";
        _sequenceLockSql = _dialect.Render(new SqlTransactionLock(["SequenceLockKey"]));
        _sequenceBlockSql = _RenderSequenceBlock();
        _parkReceivedSql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_receivedTable} SET {_deferReceivedRetrySet} WHERE {_t.Id}=@Id AND {_t.SequenceKey} IS NOT NULL AND NOT ({_t.LeaseState} = {_t.ActiveLease} AND {_t.LeaseExpiresAt} > {SqlDialectTokens.Now}) AND {_terminalGuard};"
            )
        );
        _missingSubscriptionCondition =
        [
            _RenderMissingSubscriptionCondition(delayed: false),
            _RenderMissingSubscriptionCondition(delayed: true),
        ];
        _inboxRoutabilitySet =
        [
            _RenderInboxRoutabilitySet(orphaned: false),
            _RenderInboxRoutabilitySet(orphaned: true),
        ];
        _inboxRoutabilityCondition =
            $"{_t.IntentType}=@IntentType AND {_t.Generation}=@Generation AND {_t.GenerationIncarnationId}=@GenerationIncarnationId AND {_t.AttemptId}=@AttemptId";
        _leaseAndDueReturning = [.. _t.LeaseColumnNames, _dialect.Name("NextRetryAt")];
        _admitInboxSql = _RenderAdmitInbox();
        _readInboxGenerationSql = _RenderReadInboxGeneration(exceptAdmitted: false);
        _readOtherInboxGenerationSql = _RenderReadInboxGeneration(exceptAdmitted: true);
        ClaimDelayedSqlForTest = _RenderClaimDelayed();
        ClaimStaleQueuedSqlForTest = _RenderClaimStaleQueued();
        _batchReceiveSql = _RenderBatchReceive();
    }

    /// <summary>
    /// Renders the lookup of the row that stands before a keyed row: the earliest one of the key that is unfinished or
    /// that parks it, its due time beside the same database-clock reading, and whether it parks the key.
    /// </summary>
    private string _RenderSequenceBlock()
    {
        // A replayed row stands at the place it took over, every other row at its own number. Each kind is read in its
        // own index order, so finding the earliest of both sorts two rows however long the key's backlog is.
        string earliest(string kind, string position, string positionFilter) => $"""
            SELECT * FROM (
                SELECT {_t.NextRetryAt} AS due_at, {position} AS place, CASE WHEN {_t.HoldsParkedKey} THEN 1 ELSE 0 END AS is_parked
                FROM {_receivedTable}
                WHERE {_t.Version} = @Version
                  AND {_t.ConsumerIdentity} = @ConsumerIdentity
                  AND {_t.SequenceKey} = @SequenceKey
                  AND {_t.SequenceKey} IS NOT NULL
                  AND {_t.SequencePosition} {positionFilter}
                  AND {position} < @SequenceNo
                  AND ({_terminalGuard} OR {_t.HoldsParkedKey})
                ORDER BY {position}
                {_dialect.Limit("Limit")}
            ) earliest_{kind}
            """;

        return _dialect.Render(
            new SqlClockedStatement(
                $"""
                SELECT b.due_at, {SqlDialectTokens.Now}, b.is_parked
                FROM (
                {earliest("admitted", _t.SequenceNo, "IS NULL")}
                UNION ALL
                {earliest("replayed", _t.SequencePosition, "IS NOT NULL")}
                ) b
                ORDER BY b.place
                {_dialect.Limit("Limit")};
                """
            )
        );
    }

    /// <summary>
    /// Creates the storage for <paramref name="storage"/> from the application's services, its message ids drawn from
    /// the sequential generator keyed by <paramref name="guidType"/>, the order the engine's primary key sorts best.
    /// <paramref name="holdsReceived"/> is <see langword="false"/> for an additional outbox, whose database holds the
    /// published table only.
    /// </summary>
    public static RelationalDataStorage Create(
        IServiceProvider services,
        RelationalMessagingStorage storage,
        IStorageTableNames tableNames,
        SequentialGuidType guidType,
        bool holdsReceived = true
    )
    {
        return new RelationalDataStorage(
            storage,
            services.GetRequiredService<IOptions<MessagingOptions>>(),
            services.GetRequiredService<IOptions<MessagingStorageOptions>>(),
            tableNames,
            services.GetRequiredService<IMessageSerializer>(),
            services.GetRequiredKeyedService<IGuidGenerator>(guidType),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<INodeMembership>(),
            services.GetRequiredService<ILogger<RelationalDataStorage>>(),
            holdsReceived,
            services.GetService<MessagingMetrics>()
        )
        {
            StoreInterceptor = services.GetService<IOutboxStoreInterceptor>(),
        };
    }

    private IOutboxStoreInterceptor? StoreInterceptor { get; init; }

    /// <summary>
    /// Test hook invoked inside <see cref="AdmitReceivedMessageAsync"/> right after a keyed insert succeeds and before
    /// its transaction commits, so concurrency tests can hold an uncommitted admission deterministically without sleeps.
    /// </summary>
    internal Func<CancellationToken, Task>? OnAfterKeyedAdmissionInsertForTest { get; set; }

    internal (RelationalMessagingStorage Database, MessagingTables Tables, int Timeout) GetRelationalContext() =>
        (_storage, _t, CommandTimeoutSeconds);

    private MessagingOptions Options => _messagingOptions.Value;

    private int CommandTimeoutSeconds => (int)Math.Min(Math.Ceiling(Options.CommandTimeout.TotalSeconds), int.MaxValue);

    DeliveryCoordination IDeliveryCoordinationResolver.Resolve(IUnitOfWork unitOfWork)
    {
        // A unit with no resource is not the same as no unit: this storage writes the row into the unit's own
        // relational transaction, so it has nothing to join and must say so rather than report "no unit" and
        // let the caller's row be written standalone outside the transaction they opened.
        if (unitOfWork.Resource is not IRelationalUnitOfWorkResource relational)
        {
            return DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.MissingRelationalCapability);
        }

        if (
            relational.Transaction is not { } transaction
            || !_dialect.TransactionType.IsInstanceOfType(transaction)
            || transaction.Connection is not { } connection
        )
        {
            return DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.StorageProvider);
        }

        // Npgsql keeps Connection populated after commit, so a committed-but-undisposed transaction passes the check
        // above; the resource knows its transaction finished, and a dead transaction must not be handed to the
        // outbox writer as joinable.
        if (relational.IsTransactionCompleted)
        {
            return DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.TransactionCompleted);
        }

        // Every integration event of a save resolves against the same unit, so the identity check runs once per unit.
        if (
            !RelationalDatabaseIdentity.IsSameDatabase(
                unitOfWork,
                _storage,
                static storage => storage.CreateConnection(),
                connection
            )
        )
        {
            return DeliveryCoordination.Incompatible(DeliveryCoordinationMismatch.Database);
        }

        return DeliveryCoordination.Compatible(unitOfWork, transaction);
    }

    DbConnection IRelationalOutboxStorage.CreateIdentityConnection() => _storage.CreateConnection();

    string IRelationalOutboxStorage.Schema => _t.Schema;

    /// <summary>Returns the monitoring API for querying message statistics and dashboard data against this storage.</summary>
    /// <summary>The database provider, such as <c>PostgreSQL</c>, for diagnostics that must not name the connection.</summary>
    internal string ProviderName => _dialect.DisplayName;

    public IMonitoringApi GetMonitoringApi()
    {
        return new RelationalMonitoringApi(_storage, _t, _messagingOptions, _serializer, _timeProvider, _holdsReceived);
    }

    public IInboxOperationsApi GetInboxOperationsApi() => this;

    public IScheduledDeliveryOperationsApi GetScheduledDeliveryOperationsApi() => this;

    /// <summary>Opens nothing: creates an unopened connection to the storage's database.</summary>
    private DbConnection _CreateConnection() => _storage.CreateConnection();

    private bool _IsReceived(string table) => string.Equals(table, _receivedTable, StringComparison.Ordinal);

    /// <summary>Equality that also holds when both sides are null.</summary>
    private static string _Same(string column, string parameter)
    {
        return $"({column} = @{parameter} OR ({column} IS NULL AND @{parameter} IS NULL))";
    }

    /// <summary>
    /// The fence an inbox attempt carries: a non-inbox row passes, and an inbox row passes only while it is still the
    /// attempt the caller holds, so a stale attempt cannot rewrite a generation another attempt now owns.
    /// </summary>
    private string _InboxAttemptGuard(bool matchStorageId)
    {
        var storageId = matchStorageId ? $"{_t.Id}=@InboxStorageId AND " : "";

        return $"({_t.IsInboxRecord} = {_t.False} OR ({storageId}{_t.IntentType}=@InboxIntentType AND {_t.Generation}=@InboxGeneration AND {_t.GenerationIncarnationId}=@InboxGenerationIncarnationId AND {_t.AttemptId}=@InboxAttemptId AND {_t.LeaseGeneration}=@InboxLeaseGeneration))";
    }

    /// <summary>Binds the parameters <see cref="_InboxAttemptGuard"/> reads; all null for a non-inbox message.</summary>
    private void _BindInboxAttempt(DbCommand command, InboxAttemptFence? fence, bool matchStorageId)
    {
        if (matchStorageId)
        {
            _dialect.AddParameter(command, "InboxStorageId", SqlColumnType.Guid, fence?.StorageId);
        }

        _dialect.AddParameter(
            command,
            "InboxIntentType",
            SqlColumnType.Int16,
            fence is null ? null : MessageLaneCompatibility.ToPersistedValue(fence.Lane)
        );
        _dialect.AddParameter(command, "InboxGeneration", SqlColumnType.Int64, fence?.Generation);
        _dialect.AddParameter(
            command,
            "InboxGenerationIncarnationId",
            SqlColumnType.Guid,
            fence?.GenerationIncarnationId
        );
        _dialect.AddParameter(command, "InboxAttemptId", SqlColumnType.Guid, fence?.AttemptId);
        _dialect.AddParameter(command, "InboxLeaseGeneration", SqlColumnType.Int64, fence?.LeaseGeneration);
    }

    private void _BindVersion(DbCommand command)
    {
        _dialect.AddParameter(command, "Version", SqlColumnType.Text(_VersionMaxLength), MessagingKeys.StoredVersion);
    }

    /// <summary>The holder this node records on every lease it takes, or <see langword="null" /> without membership.</summary>
    private string? LeaseHolder => _nodeMembership.GetLeaseHolder();

    /// <summary>The fenced-row view of the published or received table.</summary>
    private FencedRowTable<Guid> _LeaseTable(string table) => _IsReceived(table) ? _t.ReceivedLease : _t.PublishedLease;

    /// <summary>The token of the lease generation <paramref name="message" /> holds on <paramref name="table" />.</summary>
    private static FencedRow<Guid> _LeaseRow(FencedRowTable<Guid> table, MediumMessage message)
    {
        return new FencedRow<Guid>(table.Name, message.StorageId, message.Lease.Generation);
    }

    /// <summary>
    /// A consumer write for a fenced-row verb: the verb sets no command timeout, so the bind applies the storage's.
    /// </summary>
    private FencedRowWrite _Write(
        string? set = null,
        string? condition = null,
        IReadOnlyList<string>? returning = null,
        Action<DbCommand>? bind = null
    )
    {
        var timeout = CommandTimeoutSeconds;

        return new FencedRowWrite(set, condition, returning, command =>
        {
            command.CommandTimeout = timeout;
            bind?.Invoke(command);
        });
    }

    /// <summary>
    /// Assignments that end whatever attempt holds the row as revoked, for an operator or unfenced write that rewrites a
    /// row without holding its lease; the fenced-row verbs need the generation, and these writes never had one.
    /// </summary>
    /// <param name="unless">A condition under which the held lease survives the write, or <see langword="null"/>.</param>
    /// <param name="ending">The state the held lease ends in: revoked by default, settled for a row the write ends.</param>
    private string _RevokeAnyLeaseAssignments(string? unless = null, RowLeaseState ending = RowLeaseState.Revoked)
    {
        var revoked = ((short)ending).ToString(CultureInfo.InvariantCulture);
        var held = unless is null
            ? $"{_t.LeaseState} = {_t.ActiveLease}"
            : $"{_t.LeaseState} = {_t.ActiveLease} AND NOT ({unless})";

        return $"{_t.LeaseState}=CASE WHEN {held} THEN {revoked} ELSE {_t.LeaseState} END, "
            + $"{_t.LeaseTakeoverCount}=CASE WHEN {held} THEN 0 ELSE {_t.LeaseTakeoverCount} END";
    }

    /// <summary>Binds the parameters <see cref="_nextRetryAtAssignment"/> reads.</summary>
    private void _BindRetryDelay(DbCommand command, RetryDelay? retryDelay)
    {
        _dialect.AddParameter(command, "HasRetryDelay", SqlColumnType.Boolean, retryDelay.HasValue);
        _dialect.AddParameter(command, "KeepsLaterDue", SqlColumnType.Boolean, retryDelay?.KeepsLaterDue ?? false);
        _dialect.AddDuration(command, "RetryDelay", retryDelay?.Delay ?? TimeSpan.Zero);
    }

    /// <summary>
    /// The envelope's stored form: the content the caller already serialized for <see cref="MediumMessage.Origin"/>
    /// when it supplied one, otherwise a fresh serialization of it.
    /// </summary>
    private string _ContentOf(MediumMessage message)
    {
        return string.IsNullOrEmpty(message.Content) ? _serializer.Serialize(message.Origin) : message.Content;
    }

    /// <summary>
    /// Re-serializes a mutated envelope and re-establishes the <c>Content == Serialize(Origin)</c> invariant on
    /// the caller's in-memory copy, so a later retry pickup that reads the row sees what this write persisted.
    /// </summary>
    private string _RefreshContent(MediumMessage message)
    {
        var content = _serializer.Serialize(message.Origin);
        message.Content = content;

        return content;
    }

    /// <summary>
    /// Runs <paramref name="body"/> in the caller's transaction when one is given, otherwise in a transaction of its
    /// own, retried on a transient fault raised before its commit.
    /// </summary>
    private Task<T> _RunAsync<T>(
        string operation,
        DbTransaction? transaction,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        if (transaction is null)
        {
            return SqlAutonomousTransaction
                .RunAsync(operation, _CreateConnection, body, TimeProvider.System, cancellationToken)
                .AsTask();
        }

        var connection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The supplied DbTransaction has no active Connection — it may have already been committed or rolled back."
            );

        return body(connection, transaction, cancellationToken);
    }

    /// <summary>
    /// Runs a fenced transition of one row by its id and reports whether it applied, with the columns it wrote. The
    /// transition's fence and assignments read the database clock as <see cref="SqlDialectTokens.Now"/>.
    /// </summary>
    private Task<T> _TransitionAsync<T>(
        string operation,
        DbTransaction? transaction,
        string table,
        string fence,
        string set,
        IReadOnlyList<string> returning,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        return _RunTransitionAsync(
            operation,
            transaction,
            _RenderTransition(table, fence, set, returning),
            bind,
            read,
            cancellationToken
        );
    }

    /// <summary>Renders the locking read and the fenced transition of one row by its id.</summary>
    private string _RenderTransition(string table, string fence, string set, IReadOnlyList<string> returning)
    {
        // The locking read waits out any other writer of the row first, so the transition reads the database clock
        // after that wait: a lease or due time is never decided on a clock read before it.
        return _dialect.Render(new SqlLockedRead(table, _idKey, [_t.Id]))
            + "\n"
            + _dialect.Render(new SqlFencedTransition(table, _idKey, fence, set, returning));
    }

    /// <summary>Runs a transition rendered by <see cref="_RenderTransition"/>.</summary>
    private Task<T> _RunTransitionAsync<T>(
        string operation,
        DbTransaction? transaction,
        string sql,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            operation,
            transaction,
            (connection, tx, ct) =>
                RelationalCommand.ExecuteReaderAsync(
                    connection,
                    tx,
                    sql,
                    CommandTimeoutSeconds,
                    bind,
                    async (reader, token) =>
                    {
                        await RelationalCommand.SkipResultsAsync(reader, 1, token).ConfigureAwait(false);

                        return await read(reader, token).ConfigureAwait(false);
                    },
                    ct
                ),
            cancellationToken
        );
    }

    /// <summary>
    /// Deletes rows this transaction already holds locks on, one key seek per row: a list predicate an engine may answer
    /// with a scan would wait on rows other transactions hold, which the selection that locked these rows skipped.
    /// </summary>
    private async Task<int> _DeleteLockedAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        string idColumn,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        var deleted = 0;
        foreach (var chunk in ids.Chunk(_MaxCommandParameters))
        {
            var list = string.Join(
                ',',
                Enumerable.Range(0, chunk.Length).Select(static i => "@Id" + i.ToString(CultureInfo.InvariantCulture))
            );
            deleted += await RelationalCommand
                .ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    $"DELETE FROM {table} WHERE {idColumn} IN ({list});",
                    CommandTimeoutSeconds,
                    command =>
                    {
                        for (var i = 0; i < chunk.Length; i++)
                        {
                            _dialect.AddParameter(
                                command,
                                "Id" + i.ToString(CultureInfo.InvariantCulture),
                                SqlColumnType.Guid,
                                chunk[i]
                            );
                        }
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return deleted;
    }

    /// <summary>Reads whether a fenced transition applied.</summary>
    private static async Task<bool> _ReadAppliedAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.GetBoolean(0);
    }

    private static async Task<DateTimeOffset?> _ReadInstantAsync(
        DbDataReader reader,
        int ordinal,
        CancellationToken cancellationToken
    )
    {
        return await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(ordinal, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> _ReadStringAsync(
        DbDataReader reader,
        int ordinal,
        CancellationToken cancellationToken
    )
    {
        return await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(ordinal);
    }

    private static PoisonMessage _CreatePoisonMessage(Guid storageId, Exception exception)
    {
        return new(storageId, $"{exception.GetType().FullName}: {exception.Message}");
    }

    private readonly record struct PoisonMessage(Guid StorageId, string ExceptionInfo);
}
