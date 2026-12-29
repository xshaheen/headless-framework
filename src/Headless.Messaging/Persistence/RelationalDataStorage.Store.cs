// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Retry;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

internal sealed partial class RelationalDataStorage
{
    /// <summary>
    /// How many times a redelivery that found its row gone looks for it again. A row disappears between the insert
    /// that found it and the read that locks it only when it is deleted in that instant.
    /// </summary>
    private const int _ReceivedStoreAttempts = 3;

    private const string _NoTransactionConnection =
        "The supplied DbTransaction has no active Connection — it may have already been committed or rolled back.";

    /// <summary>
    /// Persists a published outbox message to the published table. When <paramref name="transaction"/>
    /// is supplied the INSERT participates in the caller's database transaction (transactional outbox).
    /// </summary>
    /// <returns>The stored <c>MediumMessage</c> with its generated <c>StorageId</c> and timestamps populated.</returns>
    public ValueTask<MediumMessage> StoreMessageAsync(
        string name,
        MediumMessage message,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        return _StoreMessageAsync(name, message, publishAt: null, transaction, cancellationToken);
    }

    public ValueTask<MediumMessage> StoreScheduledMessageAsync(
        string name,
        MediumMessage message,
        DateTimeOffset publishAt,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        return _StoreMessageAsync(name, message, publishAt, transaction, cancellationToken);
    }

    /// <summary>
    /// Persists a published outbox message built from a raw <c>Message</c> payload to the published table.
    /// Convenience overload that wraps <paramref name="content"/> in a <c>MediumMessage</c> before storing.
    /// </summary>
    /// <returns>The stored <c>MediumMessage</c> with its generated <c>StorageId</c> and timestamps populated.</returns>
    public ValueTask<MediumMessage> StoreMessageAsync(
        string name,
        Message content,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        return StoreMessageAsync(
            name,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = content,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            transaction,
            cancellationToken
        );
    }

    /// <summary>Renders the insert of a published message, stamped and scheduled by the database clock.</summary>
    private string _RenderStorePublished()
    {
        // The database clock stamps Added and decides when the row falls due, the same clock the retry pickup and
        // the delayed claim compare against, so a replica whose clock is skewed cannot make a row due early or late.
        // A publish time within a minute of now goes straight to Queued; a later one waits as Delayed.
        return _dialect.Render(
            new SqlInsert(
                _publishedTable,
                [
                    _t.Id,
                    _t.Version,
                    _t.Name,
                    _t.Content,
                    _t.IntentType,
                    _t.Retries,
                    _t.InlineAttempts,
                    _t.Added,
                    _t.ExpiresAt,
                    _t.NextRetryAt,
                    _t.StatusName,
                    _t.MessageId,
                    _t.Transport,
                    _t.CorrelationId,
                    _t.CausationId,
                    _t.ChangedAt,
                    .. _FirstAttemptLeaseColumns(),
                ],
                [
                    "@Id",
                    "@Version",
                    "@Name",
                    "@Content",
                    "@IntentType",
                    "0",
                    "@FirstAttempt",
                    SqlDialectTokens.Now,
                    "@ExpiresAt",
                    $"CASE WHEN @ExpiresAt IS NULL THEN {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Grace")} END",
                    $"CASE WHEN @ExpiresAt IS NULL THEN '{nameof(StatusName.Scheduled)}' WHEN @ExpiresAt <= {_dialect.ShiftByDuration(SqlDialectTokens.Now, "QueueWindow")} THEN '{nameof(StatusName.Queued)}' ELSE '{nameof(StatusName.Delayed)}' END",
                    "@MessageId",
                    "@Transport",
                    "@CorrelationId",
                    "@CausationId",
                    SqlDialectTokens.Now,
                    .. _FirstAttemptLeaseValues(),
                ],
                [_t.Added, _t.NextRetryAt, _t.LeaseExpiresAt]
            )
        );
    }

    /// <summary>The columns an insert that can lease its row for the first attempt writes beside the attempt counter.</summary>
    private string[] _FirstAttemptLeaseColumns() =>
        [_t.LeaseGeneration, _t.LeaseState, _t.LeaseExpiresAt, _t.LeaseHolder];

    /// <summary>
    /// The values of <see cref="_FirstAttemptLeaseColumns"/>. <c>@FirstAttempt</c> is 1 for a row its insert leases, which
    /// makes it the first generation and an active lease, and 0 for a row that starts idle. The database clock sets the
    /// expiry from the same reading that sets when the relay may pick the row up.
    /// </summary>
    private string[] _FirstAttemptLeaseValues() =>
        [
            "@FirstAttempt",
            $"CASE WHEN @FirstAttempt = 1 THEN {_t.ActiveLease} ELSE 0 END",
            $"CASE WHEN @FirstAttempt = 1 THEN {_dialect.ShiftByDuration(SqlDialectTokens.Now, "FirstLease")} END",
            "@LeaseHolder",
        ];

    private void _BindFirstAttemptLease(DbCommand command, FirstAttemptLease? lease)
    {
        _dialect.AddParameter(command, "FirstAttempt", SqlColumnType.Int16, lease is null ? (short)0 : (short)1);
        _dialect.AddDuration(command, "FirstLease", lease?.Duration ?? TimeSpan.Zero);
        _dialect.AddParameter(
            command,
            "LeaseHolder",
            SqlColumnType.Text(_t.PublishedLease.HolderMaxLength),
            lease is null ? null : LeaseHolder
        );
    }

    public MediumMessage CreatePublishedMessage(MediumMessage message, DateTimeOffset? publishAt)
    {
        // A row that waits for its publish time is dispatched by whichever host claims it then.
        var firstAttemptLease = publishAt is null ? message.FirstAttemptLease : null;

        return new MediumMessage
        {
            StorageId = _guidGenerator.Create(),
            Origin = message.Origin,
            Content = _ContentOf(message),
            Lane = message.Lane,
            TransportName = message.TransportName,
            ExpiresAt = publishAt,
            Retries = 0,
            InlineAttempts = firstAttemptLease is null ? 0 : 1,
            FirstAttemptLease = firstAttemptLease,
        };
    }

    /// <summary>
    /// Inserts published rows of one transaction as one insert statement each, sent together where the provider
    /// batches commands, so a run of rows costs one round trip instead of one per row.
    /// </summary>
    /// <remarks>
    /// Each row stays its own statement, so it reads the database clock exactly as a single store does, and the
    /// rows are written in the order given. A provider that cannot batch runs the statements one by one.
    /// </remarks>
    public async ValueTask StorePublishedMessagesAsync(
        IReadOnlyList<(string Name, MediumMessage Message)> rows,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNull(transaction);

        if (rows.Count == 0)
        {
            return;
        }

        var connection = transaction.Connection ?? throw new InvalidOperationException(_NoTransactionConnection);
        var binds = new Action<DbCommand>[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var (name, message) = rows[i];
            StoreInterceptor?.BeforeStore(name, message, transaction);
            binds[i] = command => _BindStorePublished(command, name, message);
        }

        await RelationalCommand
            .ExecuteBatchReaderAsync(
                connection,
                transaction,
                _storePublishedSql,
                CommandTimeoutSeconds,
                binds,
                _MaxCommandParameters,
                (reader, index, ct) => _ReadStoredPublishedAsync(reader, rows[index].Message, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        // An interceptor may inspect the transaction. Release the batch reader before handing it back.
        if (StoreInterceptor is { } interceptor)
        {
            foreach (var (name, message) in rows)
            {
                interceptor.AfterStore(name, message, transaction);
            }
        }
    }

    private async ValueTask<MediumMessage> _StoreMessageAsync(
        string name,
        MediumMessage message,
        DateTimeOffset? publishAt,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        var stored = CreatePublishedMessage(message, publishAt);
        StoreInterceptor?.BeforeStore(name, stored, transaction);

        await using var ownedConnection = transaction is null ? _CreateConnection() : null;
        var connection = transaction?.Connection
            ?? ownedConnection
            ?? throw new InvalidOperationException(_NoTransactionConnection);

        await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction,
                _storePublishedSql,
                CommandTimeoutSeconds,
                command => _BindStorePublished(command, name, stored),
                async (reader, ct) =>
                {
                    await _ReadStoredPublishedAsync(reader, stored, ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        StoreInterceptor?.AfterStore(name, stored, transaction);

        return stored;
    }

    private void _BindStorePublished(DbCommand command, string name, MediumMessage stored)
    {
        _dialect.AddParameter(command, "Id", SqlColumnType.Guid, stored.StorageId);
        _BindVersion(command);
        _dialect.AddParameter(command, "Name", _NameType, name);
        _dialect.AddParameter(command, "Content", _ContentType, stored.Content);
        _dialect.AddParameter(
            command,
            "IntentType",
            SqlColumnType.Int16,
            MessageLaneCompatibility.ToPersistedValue(stored.Lane)
        );
        _dialect.AddParameter(command, "ExpiresAt", SqlColumnType.Timestamp, stored.ExpiresAt);
        _dialect.AddDuration(command, "Grace", Options.RetryPolicy.InitialDispatchGrace);
        _dialect.AddDuration(command, "QueueWindow", TimeSpan.FromMinutes(1));
        _dialect.AddParameter(command, "MessageId", _MessageIdType, stored.Origin.Id);
        _dialect.AddParameter(command, "Transport", _TransportType, stored.TransportName);
        _dialect.AddParameter(
            command,
            "CorrelationId",
            _CorrelationType,
            StoredCorrelation.CorrelationId(stored.Origin.Headers)
        );
        _dialect.AddParameter(
            command,
            "CausationId",
            _CorrelationType,
            StoredCorrelation.CausationId(stored.Origin.Headers)
        );
        _BindFirstAttemptLease(command, stored.FirstAttemptLease);
    }

    /// <summary>Mirrors onto <paramref name="stored"/> what the database clock stamped on the row it was inserted as.</summary>
    private async Task _ReadStoredPublishedAsync(
        DbDataReader reader,
        MediumMessage stored,
        CancellationToken cancellationToken
    )
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The message insert returned no row.");
        }

        stored.Added = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
        stored.NextRetryAt = await _ReadInstantAsync(reader, 1, cancellationToken).ConfigureAwait(false);
        if (stored.FirstAttemptLease is not null)
        {
            var expiresAt = await _ReadInstantAsync(reader, 2, cancellationToken).ConfigureAwait(false);
            stored.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, expiresAt, LeaseHolder, TakeoverCount: 0);
        }
    }

    /// <summary>
    /// Stores a received message that failed before it could be dispatched, using its raw serialized
    /// <paramref name="content"/> string. The row is written directly into the terminal <c>Failed</c> state with no
    /// <c>NextRetryAt</c>, which keeps the retry path off it; no consume attempt ran, so it records zero retries.
    /// </summary>
    /// <returns>Whether the row was stored, already recorded the message as failed, or was refused.</returns>
    public async ValueTask<ReceivedExceptionStoreOutcome> StoreReceivedExceptionMessageAsync(
        string name,
        string consumerIdentity,
        string content,
        string? exceptionInfo = null,
        CancellationToken cancellationToken = default
    )
    {
        var origin = _serializer.DeserializeRequired(content);
        return await StoreReceivedExceptionMessageAsync(
                name,
                consumerIdentity,
                new MediumMessage
                {
                    StorageId = Guid.Empty,
                    Origin = origin,
                    Content = content,
                    Lane = MessageLane.Bus,
                },
                exceptionInfo,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a received message that failed before it could be dispatched, using a pre-built
    /// <c>MediumMessage</c>. The row is written directly into the terminal <c>Failed</c> state with no
    /// <c>NextRetryAt</c>, which keeps the retry path off it; no consume attempt ran, so it records zero retries.
    /// </summary>
    /// <returns>Whether the row was stored, already recorded the message as failed, or was refused.</returns>
    public async ValueTask<ReceivedExceptionStoreOutcome> StoreReceivedExceptionMessageAsync(
        string name,
        string consumerIdentity,
        MediumMessage message,
        string? exceptionInfo = null,
        CancellationToken cancellationToken = default
    )
    {
        var row = new ReceivedRow(
            _guidGenerator.Create(),
            name,
            consumerIdentity,
            _ContentOf(message),
            message.Lane,
            message.Origin.Id,
            Retries: 0,
            message.InlineAttempts,
            StatusName.Failed,
            exceptionInfo,
            message.FailureFingerprint ?? MessagingFailureFingerprints.Poison,
            ExpiresAfter: Options.FailedMessageRetention,
            DueAfter: null,
            // Written terminal, so it never holds its key.
            SequenceKey: null
        )
        {
            CorrelationId = StoredCorrelation.CorrelationId(message.Origin.Headers),
            CausationId = StoredCorrelation.CausationId(message.Origin.Headers),
        };

        var (stored, alreadyFailed) = await _StoreReceivedAsync(
                "messaging.store_received_exception_message",
                row,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (stored is not null)
        {
            return ReceivedExceptionStoreOutcome.Stored;
        }

        return alreadyFailed ? ReceivedExceptionStoreOutcome.AlreadyFailed : ReceivedExceptionStoreOutcome.Refused;
    }

    /// <summary>
    /// Persists an inbound message to the received table. Concurrent broker redeliveries of the same message to one
    /// consumer collapse to one row on the byte-exact hash of <c>(Version, MessageId, IntentType, ConsumerIdentity)</c>,
    /// while each consumer that receives the message keeps its own row; the terminal-row guard ensures already-completed
    /// rows are never overwritten.
    /// </summary>
    /// <returns>The stored <c>MediumMessage</c> with its generated <c>StorageId</c> and timestamps populated.</returns>
    public async ValueTask<MediumMessage> StoreReceivedMessageAsync(
        string name,
        string consumerIdentity,
        MediumMessage message,
        CancellationToken cancellationToken = default
    )
    {
        // A guard-blocked redelivery writes nothing, so its snapshot keeps these application-clock values; the
        // stored row's own times are adopted below whenever the store wrote it.
        var added = _timeProvider.GetUtcNow();
        var mediumMessage = new MediumMessage
        {
            StorageId = _guidGenerator.Create(),
            Origin = message.Origin,
            Content = _ContentOf(message),
            Lane = message.Lane,
            Added = added,
            ExpiresAt = null,
            NextRetryAt = added.Add(Options.RetryPolicy.InitialDispatchGrace),
            Retries = 0,
            InlineAttempts = 0,
            SequenceKey = message.SequenceKey,
        };

        var row = new ReceivedRow(
            mediumMessage.StorageId,
            name,
            consumerIdentity,
            mediumMessage.Content,
            mediumMessage.Lane,
            message.Origin.Id,
            Retries: 0,
            InlineAttempts: 0,
            StatusName.Scheduled,
            ExceptionInfo: null,
            FailureFingerprint: null,
            ExpiresAfter: null,
            DueAfter: Options.RetryPolicy.InitialDispatchGrace,
            message.SequenceKey
        )
        {
            Delivery = true,
            CorrelationId = StoredCorrelation.CorrelationId(message.Origin.Headers),
            CausationId = StoredCorrelation.CausationId(message.Origin.Headers),
        };

        // Adopt the authoritative persisted row: a redelivery that rewrites an existing row keeps that row's id and
        // counters, so the generated id would make the caller's later state change (by id) a no-op, and fresh counters
        // would fail its lease-and-reserve, which compares them with the row's.
        var (written, _) = await _StoreReceivedAsync("messaging.store_received_message", row, cancellationToken)
            .ConfigureAwait(false);
        if (written is { } stored)
        {
            mediumMessage.StorageId = stored.Id;
            mediumMessage.Added = stored.Added;
            mediumMessage.NextRetryAt = stored.NextRetryAt;
            mediumMessage.Retries = stored.Retries;
            mediumMessage.InlineAttempts = stored.InlineAttempts;
        }

        return mediumMessage;
    }

    /// <summary>
    /// Persists an inbound message built from a raw <c>Message</c> payload to the received table.
    /// Convenience overload that wraps <paramref name="message"/> in a <c>MediumMessage</c> before storing.
    /// </summary>
    /// <returns>The stored <c>MediumMessage</c> with its generated <c>StorageId</c> and timestamps populated.</returns>
    public ValueTask<MediumMessage> StoreReceivedMessageAsync(
        string name,
        string consumerIdentity,
        Message message,
        CancellationToken cancellationToken = default
    )
    {
        return StoreReceivedMessageAsync(
            name,
            consumerIdentity,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = message,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken
        );
    }

    /// <summary>A received row as a store writes it.</summary>
    /// <param name="ExpiresAfter">How long past the database clock the row expires, or <see langword="null"/> for never.</param>
    /// <param name="DueAfter">How long past the database clock the row falls due, or <see langword="null"/> for never.</param>
    /// <param name="SequenceKey">The sequential consumer's key, or <see langword="null"/> when the row holds none.</param>
    private sealed record ReceivedRow(
        Guid Id,
        string Name,
        string ConsumerIdentity,
        string Content,
        MessageLane Lane,
        string MessageId,
        int Retries,
        int InlineAttempts,
        StatusName Status,
        string? ExceptionInfo,
        string? FailureFingerprint,
        TimeSpan? ExpiresAfter,
        TimeSpan? DueAfter,
        string? SequenceKey
    )
    {
        /// <summary>
        /// Whether the row is a delivery to dispatch, rather than one written terminal. A delivery's redelivery
        /// rewrites only a due row and keeps its failure history.
        /// </summary>
        public bool Delivery { get; init; }

        /// <summary>The correlation id of the message the row holds, or <see langword="null"/> when it has none the store keeps.</summary>
        public string? CorrelationId { get; init; }

        /// <summary>The causation id of the message the row holds, or <see langword="null"/> when it has none the store keeps.</summary>
        public string? CausationId { get; init; }
    }

    /// <summary>
    /// Renders the statements that store a received message: the first-delivery insert, the redelivery's locking read,
    /// and its rewrite, with the expiry and due time read from the database clock only when the delivery carries them.
    /// A <paramref name="delivery"/> rewrite leaves a row whose retry or deferral is still ahead alone, and keeps the
    /// status and failure history of the row it rewrites. Any other rewrite leaves a row that recorded an outcome alone.
    /// </summary>
    private ReceivedStoreSql _RenderStoreReceived(bool hasExpiry, bool hasDue, bool delivery = false)
    {
        var expiresAt = hasExpiry ? _dialect.ShiftByDuration(SqlDialectTokens.Now, "ExpiresAfter") : "NULL";
        var nextRetryAt = hasDue ? _dialect.ShiftByDuration(SqlDialectTokens.Now, "DueAfter") : "NULL";
        SqlKeyColumn[] identity = [new(_t.ConsumerIdentityHash, "ConsumerIdentityHash")];
        var nonInbox = $"{_t.IsInboxRecord} = {_t.False}";

        var insertSql = _dialect.Render(
            new SqlInsertIfAbsent(
                _receivedTable,
                identity,
                [
                    _t.Version,
                    _t.MessageId,
                    _t.ConsumerIdentity,
                    _t.IntentType,
                    _t.Id,
                    _t.Name,
                    _t.Content,
                    _t.Retries,
                    _t.InlineAttempts,
                    _t.Added,
                    _t.ExpiresAt,
                    _t.NextRetryAt,
                    _t.StatusName,
                    _t.ExceptionInfo,
                    _t.FailureFingerprint,
                    _t.ConsumerKeyHash,
                    _t.SequenceKey,
                    _t.CorrelationId,
                    _t.CausationId,
                    _t.ChangedAt,
                ],
                [
                    "@Version",
                    "@MessageId",
                    "@ConsumerIdentity",
                    "@IntentType",
                    "@Id",
                    "@Name",
                    "@Content",
                    "@Retries",
                    "@InlineAttempts",
                    SqlDialectTokens.Now,
                    expiresAt,
                    nextRetryAt,
                    "@StatusName",
                    "@ExceptionInfo",
                    "@FailureFingerprint",
                    "@ConsumerKeyHash",
                    "@SequenceKey",
                    "@CorrelationId",
                    "@CausationId",
                    SqlDialectTokens.Now,
                ],
                [_t.Id, _t.Added, _t.NextRetryAt, _t.Retries, _t.InlineAttempts],
                nonInbox
            )
        );
        var lockSql = _dialect.Render(
            new SqlLockedRead(_receivedTable, identity, [_t.Id, _t.StatusName, _t.NextRetryAt], nonInbox)
        );
        var unleased = $"({_t.LeaseState} <> {_t.ActiveLease} OR {_t.LeaseExpiresAt} <= {SqlDialectTokens.Now})";
        // A delivery's row is rewritten only once it is due: a row whose retry back-off or circuit deferral is ahead
        // waits for it, and one whose dispatch is put off is still held by a delivery that waits on some host. A
        // delivery that failed on arrival also leaves a failed row between two attempts alone, however late its next one
        // is: retry pickup runs the content that arrived intact.
        var rewriteCondition = delivery
            ? $"{nonInbox} AND {_terminalGuard} AND {unleased} AND ({_t.NextRetryAt} IS NULL OR {_t.NextRetryAt} <= {SqlDialectTokens.Now})"
            : $"{nonInbox} AND {_t.StatusName} NOT IN ('{nameof(StatusName.Succeeded)}','{nameof(StatusName.Failed)}') AND {unleased}";
        // The redelivery runs the row as the attempt after its last one, so the status and failure history stay. The
        // correlation columns follow the redelivered envelope, so a row stored before they existed becomes findable.
        var rewriteSet = delivery
            ? $"{_t.ExpiresAt}={expiresAt}, {_t.NextRetryAt}={nextRetryAt}, {_t.Content}=@Content, {_t.SequenceKey}=@SequenceKey, {_t.CorrelationId}=@CorrelationId, {_t.CausationId}=@CausationId, {_RevokeAnyLeaseAssignments()}, {_t.StampChange}"
            : $"{_t.StatusName}=@StatusName, {_t.ExpiresAt}={expiresAt}, {_t.NextRetryAt}={nextRetryAt}, {_t.Content}=@Content, {_t.ExceptionInfo}=@ExceptionInfo, {_t.FailureFingerprint}=@FailureFingerprint, {_t.SequenceKey}=@SequenceKey, {_t.CorrelationId}=@CorrelationId, {_t.CausationId}=@CausationId, {_RevokeAnyLeaseAssignments()}, {_t.StampChange}";
        var rewriteSql = _dialect.Render(
            new SqlFencedTransition(
                _receivedTable,
                [new SqlKeyColumn(_t.Id, "Id")],
                rewriteCondition,
                rewriteSet,
                [_t.Id, _t.Added, _t.NextRetryAt, _t.Retries, _t.InlineAttempts]
            )
        );

        return new ReceivedStoreSql(insertSql, lockSql, rewriteSql);
    }

    private readonly record struct ReceivedStoreSql(string Insert, string Lock, string Rewrite);

    /// <summary>Inserts a received message, or rewrites its redelivered non-terminal, unleased row.</summary>
    /// <returns>
    /// The written row's id, database-stamped times, and counters, or <see langword="null"/> when a guard refused it,
    /// with whether the refused row already recorded the message as failed for good.
    /// </returns>
    /// <remarks>
    /// The row's identity is a partial unique index over non-inbox rows keyed by the consumer it was delivered to, so a
    /// redelivery to the same consumer finds the same row. The first delivery is one insert. A
    /// redelivery locks the existing row and rewrites it only while it is neither terminal (a redelivered message must
    /// not turn a Succeeded row back to Failed and fire OnTerminal again) nor leased (releasing the lease of an
    /// in-flight attempt would let the retry processor pick the row up mid-attempt). A delivery's redelivery also
    /// waits for a row that is not yet due, and keeps the row's status and failure history. A redelivery that failed on
    /// arrival also leaves a failed row that waits for its next attempt. The rewrite never resets the durable retry
    /// counters, and returns them. The locking read also names what refused the write, so it holds until the
    /// transaction ends.
    /// </remarks>
    private async ValueTask<(StoredReceivedRow? Written, bool AlreadyFailed)> _StoreReceivedAsync(
        string operation,
        ReceivedRow row,
        CancellationToken cancellationToken
    )
    {
        var (insertSql, lockSql, rewriteSql) = row.Delivery
            ? _storeDeliverySql
            : _storeReceivedSql[(row.ExpiresAfter is null ? 0 : 2) | (row.DueAfter is null ? 0 : 1)];

        var intentType = MessageLaneCompatibility.ToPersistedValue(row.Lane);
        var identityHash = CreateConsumerIdentityHash(row.MessageId, intentType, row.ConsumerIdentity);

        void bindIdentityHash(DbCommand command)
        {
            _dialect.AddParameter(
                command,
                "ConsumerIdentityHash",
                SqlColumnType.FixedBinary(_Sha256HashLength),
                identityHash
            );
        }

        void bindIdentityColumns(DbCommand command)
        {
            _BindVersion(command);
            _dialect.AddParameter(command, "MessageId", _MessageIdType, row.MessageId);
            _dialect.AddParameter(command, "ConsumerIdentity", _IdentityType, row.ConsumerIdentity);
            _dialect.AddParameter(command, "IntentType", SqlColumnType.Int16, intentType);
        }

        void bindValues(DbCommand command)
        {
            _dialect.AddParameter(command, "Content", _ContentType, row.Content);
            _dialect.AddParameter(command, "StatusName", _StatusType, row.Status.ToString("G"));
            _dialect.AddParameter(command, "ExceptionInfo", _ContentType, row.ExceptionInfo);
            _dialect.AddParameter(command, "FailureFingerprint", _FingerprintType, row.FailureFingerprint);
            _dialect.AddParameter(command, "SequenceKey", _SequenceKeyType, row.SequenceKey);
            _dialect.AddParameter(command, "CorrelationId", _CorrelationType, row.CorrelationId);
            _dialect.AddParameter(command, "CausationId", _CorrelationType, row.CausationId);

            if (row.ExpiresAfter is { } expiresAfter)
            {
                _dialect.AddDuration(command, "ExpiresAfter", expiresAfter);
            }

            if (row.DueAfter is { } dueAfter)
            {
                _dialect.AddDuration(command, "DueAfter", dueAfter);
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            if (row.SequenceKey is { } sequenceKey)
            {
                var (inserted, insertedRow) = await SqlAutonomousTransaction
                    .RunAsync(
                        operation,
                        _CreateConnection,
                        async (connection, transaction, ct) =>
                        {
                            // Serialize keyed admission with GetSequenceBlockAsync so sequence_no order matches
                            // commit visibility order on runtime sequential subscriptions as well.
                            await _LockSequenceKeyAsync(
                                    connection,
                                    transaction,
                                    MessagingKeys.StoredVersion,
                                    row.ConsumerIdentity,
                                    sequenceKey,
                                    ct
                                )
                                .ConfigureAwait(false);

                            return await RelationalCommand
                                .ExecuteReaderAsync(
                                    connection,
                                    transaction,
                                    insertSql,
                                    CommandTimeoutSeconds,
                                    command =>
                                    {
                                        bindIdentityHash(command);
                                        bindIdentityColumns(command);
                                        bindValues(command);
                                        _BindConsumerKeyHash(command, row.ConsumerIdentity);
                                        _dialect.AddParameter(command, "Id", SqlColumnType.Guid, row.Id);
                                        _dialect.AddParameter(command, "Name", _NameType, row.Name);
                                        _dialect.AddParameter(command, "Retries", SqlColumnType.Int32, row.Retries);
                                        _dialect.AddParameter(
                                            command,
                                            "InlineAttempts",
                                            SqlColumnType.Int32,
                                            row.InlineAttempts
                                        );
                                    },
                                    _ReadStoredReceivedAsync,
                                    ct
                                )
                                .ConfigureAwait(false);
                        },
                        TimeProvider.System,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (inserted)
                {
                    return (insertedRow, AlreadyFailed: false);
                }
            }
            else
            {
                await using var connection = _CreateConnection();
                // Autocommit: a first delivery is the single insert, and the insert waits out a concurrent insert of
                // the same identity instead of failing on it.
                var (inserted, insertedRow) = await RelationalCommand
                    .ExecuteReaderAsync(
                        connection,
                        transaction: null,
                        insertSql,
                        CommandTimeoutSeconds,
                        command =>
                        {
                            bindIdentityHash(command);
                            bindIdentityColumns(command);
                            bindValues(command);
                            _BindConsumerKeyHash(command, row.ConsumerIdentity);
                            _dialect.AddParameter(command, "Id", SqlColumnType.Guid, row.Id);
                            _dialect.AddParameter(command, "Name", _NameType, row.Name);
                            _dialect.AddParameter(command, "Retries", SqlColumnType.Int32, row.Retries);
                            _dialect.AddParameter(command, "InlineAttempts", SqlColumnType.Int32, row.InlineAttempts);
                        },
                        _ReadStoredReceivedAsync,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (inserted)
                {
                    return (insertedRow, AlreadyFailed: false);
                }
            }

            var (found, stored, alreadyFailed) = await SqlAutonomousTransaction
                .RunAsync(
                    operation,
                    _CreateConnection,
                    async (connection, transaction, ct) =>
                    {
                        // The locking read waits out any other writer of the row and finds its id, which the
                        // transition is keyed by.
                        var existing = await RelationalCommand
                            .ExecuteReaderAsync(
                                connection,
                                transaction,
                                lockSql,
                                CommandTimeoutSeconds,
                                bindIdentityHash,
                                _ReadExistingReceivedAsync,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (existing is not { } current)
                        {
                            return (Found: false, Stored: (StoredReceivedRow?)null, AlreadyFailed: false);
                        }

                        // No rewrite touches a row that failed for good, and the lock keeps it that way.
                        if (current.FailedForGood)
                        {
                            return (Found: true, Stored: null, AlreadyFailed: true);
                        }

                        var (transitioned, transitionedRow) = await RelationalCommand
                            .ExecuteReaderAsync(
                                connection,
                                transaction,
                                rewriteSql,
                                CommandTimeoutSeconds,
                                command =>
                                {
                                    bindValues(command);
                                    _dialect.AddParameter(command, "Id", SqlColumnType.Guid, current.Id);
                                },
                                _ReadStoredReceivedAsync,
                                ct
                            )
                            .ConfigureAwait(false);

                        return (Found: true, Stored: transitioned ? transitionedRow : null, AlreadyFailed: false);
                    },
                    TimeProvider.System,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (found)
            {
                return (stored, alreadyFailed);
            }

            if (attempt == _ReceivedStoreAttempts)
            {
                throw new InvalidOperationException(
                    "The conflicting received message row disappeared on every store attempt."
                );
            }
        }
    }

    /// <summary>Reads the row a redelivery found: its id, and whether it is failed with no retry due.</summary>
    private static async Task<(Guid Id, bool FailedForGood)?> _ReadExistingReceivedAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var isFailed = string.Equals(reader.GetString(1), nameof(StatusName.Failed), StringComparison.Ordinal);
        var nextRetryAt = await _ReadInstantAsync(reader, 2, cancellationToken).ConfigureAwait(false);
        return (reader.GetGuid(0), isFailed && nextRetryAt is null);
    }

    private static async Task<(bool Applied, StoredReceivedRow? Row)> _ReadStoredReceivedAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        if (!await _ReadAppliedAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            return (false, null);
        }

        return (
            true,
            new StoredReceivedRow(
                reader.GetGuid(1),
                await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
                await _ReadInstantAsync(reader, 3, cancellationToken).ConfigureAwait(false),
                reader.GetInt32(4),
                reader.GetInt32(5)
            )
        );
    }

    /// <summary>A received row as the store wrote it: its id, the database-stamped times, and its counters.</summary>
    private sealed record StoredReceivedRow(
        Guid Id,
        DateTimeOffset Added,
        DateTimeOffset? NextRetryAt,
        int Retries,
        int InlineAttempts
    );

    /// <summary>Deletes a single received message by its storage identifier.</summary>
    /// <returns>1 if the row was deleted; 0 if not found.</returns>
    public ValueTask<int> DeleteReceivedMessageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _DeleteByIdsAsync(_receivedTable, [id], cancellationToken);
    }

    /// <summary>Deletes a single published message by its storage identifier.</summary>
    /// <returns>1 if the row was deleted; 0 if not found.</returns>
    public ValueTask<int> DeletePublishedMessageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _DeleteByIdsAsync(_publishedTable, [id], cancellationToken);
    }

    /// <summary>Deletes a batch of received messages by their storage identifiers.</summary>
    /// <returns>The number of rows deleted.</returns>
    public ValueTask<int> DeleteReceivedMessagesAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        return _DeleteByIdsAsync(_receivedTable, ids, cancellationToken);
    }

    /// <summary>Deletes a batch of published messages by their storage identifiers.</summary>
    /// <returns>The number of rows deleted.</returns>
    public ValueTask<int> DeletePublishedMessagesAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        return _DeleteByIdsAsync(_publishedTable, ids, cancellationToken);
    }

    /// <summary>Requeues published rows that failed for good; see <see cref="IDataStorage.RequeuePublishedMessagesAsync"/>.</summary>
    /// <returns>The identifiers of the rows that were requeued.</returns>
    public async ValueTask<IReadOnlyList<Guid>> RequeuePublishedMessagesAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(ids);

        // One fenced transition per row: each row is locked and decided on the database clock by itself, so a row a
        // sender holds or a concurrent operator already requeued is left alone without failing the rest. The bulk
        // endpoint caps the batch, so a statement per row stays cheap.
        var requeued = new List<Guid>(ids.Count);
        foreach (var id in ids.Distinct())
        {
            var applied = await _TransitionAsync(
                    "messaging.requeue_published",
                    transaction: null,
                    _publishedTable,
                    $"{_t.StatusName}='{nameof(StatusName.Failed)}' AND {_t.NextRetryAt} IS NULL",
                    $"{_t.NextRetryAt}={SqlDialectTokens.Now}, {_t.Retries}=0, {_t.InlineAttempts}=0, {_t.ExpiresAt}=NULL, {_RevokeAnyLeaseAssignments()}, {_t.StampChange}",
                    [_t.Id],
                    command => _dialect.AddParameter(command, "Id", SqlColumnType.Guid, id),
                    _ReadAppliedAsync,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (applied)
            {
                requeued.Add(id);
            }
        }

        return requeued;
    }

    private async ValueTask<int> _DeleteByIdsAsync(
        string table,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        // One list parameter keeps the statement text, and its cached plan, the same whatever the count.
        var sql = $"DELETE FROM {table} WHERE {_dialect.InList(_t.Id, "Ids", SqlColumnType.Guid)};";

        await using var connection = _CreateConnection();
        return await RelationalCommand
            .ExecuteNonQueryAsync(
                connection,
                transaction: null,
                sql,
                CommandTimeoutSeconds,
                command => _dialect.AddListParameter(command, "Ids", SqlColumnType.Guid, ids),
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}
