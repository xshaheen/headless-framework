// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

#pragma warning disable CA1849 // Once a row is buffered, these small typed reads cannot add blocking I/O.

internal sealed partial class RelationalDataStorage
{
    private const int _ContractVersionMaxLength = 100;
    private const int _Sha256HashLength = 32;

    public async ValueTask<InboxAdmissionResult> AdmitReceivedMessageAsync(
        string name,
        string consumerIdentity,
        string contractVersion,
        MediumMessage message,
        long generation = 0,
        TimeSpan? inboxRetention = null,
        CancellationToken cancellationToken = default
    )
    {
        var row = _PrepareInboxAdmission(name, consumerIdentity, contractVersion, message, generation);
        var retentionSeconds = _ValidateInboxRetention(inboxRetention);

        var (inserted, stored) = await SqlAutonomousTransaction
            .RunAsync(
                "messaging.admit_received_message",
                _CreateConnection,
                async (connection, transaction, ct) =>
                {
                    if (message.SequenceKey is { } sequenceKey)
                    {
                        // Serialize keyed admission per (version, consumer, key) before the identity sequence
                        // allocates sequence_no, so commit order matches sequence_no order and GetSequenceBlockAsync
                        // cannot skip an earlier uncommitted row.
                        await _LockSequenceKeyAsync(
                                connection,
                                transaction,
                                MessagingKeys.StoredVersion,
                                consumerIdentity,
                                sequenceKey,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    for (var attempt = 1; ; attempt++)
                    {
                        var admitted = await RelationalCommand
                            .ExecuteReaderAsync(
                                connection,
                                transaction,
                                _admitInboxSql,
                                CommandTimeoutSeconds,
                                command => _BindInboxAdmission(command, name, row, retentionSeconds),
                                async (reader, token) =>
                                    await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetBoolean(0)
                                        // The winner's row comes back from the insert itself, after the applied flag.
                                        ? _ReadInboxGenerationRow(reader, offset: 1, message.Origin, row.Content)
                                        : ((MediumMessage Message, StatusName Status)?)null,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (admitted is { } winner)
                        {
                            winner.Message.FirstAttemptLease = message.FirstAttemptLease;
                            if (
                                message.SequenceKey is not null
                                && OnAfterKeyedAdmissionInsertForTest is { } onAfterInsert
                            )
                            {
                                await onAfterInsert(ct).ConfigureAwait(false);
                            }

                            return (true, winner);
                        }

                        // A duplicate, or an insert that lost the race for the key, reads the generation that holds it.
                        // If a concurrent purge deleted that row before the read-back, retry inside the same transaction
                        // so this admission can converge as the new winner.
                        var held = await _ReadInboxGenerationAsync(
                                connection,
                                transaction,
                                row.Key,
                                row.KeyHash,
                                message.Origin,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (held is { } existing)
                        {
                            return (false, existing);
                        }

                        if (attempt == _ReceivedStoreAttempts)
                        {
                            throw new InvalidOperationException(
                                "Inbox admission converged without an authoritative generation row."
                            );
                        }
                    }
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new InboxAdmissionResult(_DispositionOf(inserted, stored), stored.Message);
    }

    public async ValueTask<IReadOnlyList<InboxAdmissionResult>> AdmitReceivedMessagesAsync(
        string name,
        string consumerIdentity,
        string contractVersion,
        IReadOnlyList<MediumMessage> messages,
        TimeSpan? inboxRetention,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        if (messages.Count == 0)
        {
            return [];
        }

        var retentionSeconds = _ValidateInboxRetention(inboxRetention);
        var rows = new InboxAdmissionRow[messages.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            InboxAdmissionValidation.RefuseSequenceKey(messages[i]);
            rows[i] = _PrepareInboxAdmission(name, consumerIdentity, contractVersion, messages[i], generation: 0);
        }

        // Every admission locks its key until the commit, so two hosts that admit the same keys take them in one order.
        // The sort is stable, so the first copy of a key in the group is the one admitted.
        var lockOrder = Enumerable.Range(0, rows.Length).OrderBy(i => rows[i].KeyHash, _KeyHashOrder).ToArray();

        return await SqlAutonomousTransaction
            .RunAsync(
                "messaging.admit_received_messages",
                _CreateConnection,
                async (connection, transaction, ct) =>
                {
                    var results = new InboxAdmissionResult?[rows.Length];
                    var pending = lockOrder;
                    for (var attempt = 1; ; attempt++)
                    {
                        await _AdmitInboxRowsAsync(
                                connection,
                                transaction,
                                name,
                                messages,
                                rows,
                                pending,
                                retentionSeconds,
                                results,
                                ct
                            )
                            .ConfigureAwait(false);

                        // A row that lost its insert and then found no holder met a concurrent purge, so it is
                        // admitted again inside the same transaction and can become the new winner.
                        pending = [.. pending.Where(i => results[i] is null)];
                        if (pending.Length == 0)
                        {
                            return Array.ConvertAll(results, static result => result!);
                        }

                        if (attempt == _ReceivedStoreAttempts)
                        {
                            throw new InvalidOperationException(
                                "Inbox admission converged without an authoritative generation row."
                            );
                        }
                    }
                },
                TimeProvider.System,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one insert and one read-back per row of <paramref name="pending"/> in a single command batch and sets each
    /// row's result; a row left without one lost its insert to a generation that was gone by its read-back.
    /// </summary>
    private Task _AdmitInboxRowsAsync(
        DbConnection connection,
        DbTransaction transaction,
        string name,
        IReadOnlyList<MediumMessage> messages,
        InboxAdmissionRow[] rows,
        int[] pending,
        long retentionSeconds,
        InboxAdmissionResult?[] results,
        CancellationToken cancellationToken
    )
    {
        var statements = new RelationalCommand.BatchStatement[pending.Length * 2];
        for (var k = 0; k < pending.Length; k++)
        {
            var row = rows[pending[k]];
            statements[k * 2] = new RelationalCommand.BatchStatement(_admitInboxSql, command =>
                _BindInboxAdmission(command, name, row, retentionSeconds)
            );

            // The read-back skips the row this insert just stored, so a winner does not send its payload back.
            statements[(k * 2) + 1] = new RelationalCommand.BatchStatement(_readOtherInboxGenerationSql, command =>
            {
                _BindInboxRootKey(command, row.Key, row.KeyHash);
                _dialect.AddParameter(command, "Id", SqlColumnType.Guid, row.StorageId);
            });
        }

        return RelationalCommand.ExecuteBatchReaderAsync(
            connection,
            transaction,
            CommandTimeoutSeconds,
            statements,
            // Both engines cap the parameters of one statement, not of one batch, and a split would add a round trip.
            maxParameters: int.MaxValue,
            groupSize: 2,
            async (reader, statementIndex, ct) =>
            {
                var index = pending[statementIndex / 2];
                var message = messages[index];
                var isInsert = (statementIndex & 1) == 0;
                if (!await reader.ReadAsync(ct).ConfigureAwait(false) || (isInsert && !reader.GetBoolean(0)))
                {
                    return;
                }

                var stored = isInsert
                    ? _ReadInboxGenerationRow(reader, offset: 1, message.Origin, rows[index].Content)
                    : _ReadInboxGenerationRow(reader, offset: 0, message.Origin, admittedContent: null);
                if (isInsert)
                {
                    stored.Message.FirstAttemptLease = message.FirstAttemptLease;
                }

                results[index] = new InboxAdmissionResult(_DispositionOf(isInsert, stored), stored.Message);
            },
            cancellationToken
        );
    }

    private static readonly Comparer<byte[]> _KeyHashOrder = Comparer<byte[]>.Create(
        static (left, right) => left.AsSpan().SequenceCompareTo(right)
    );

    private static InboxAdmissionDisposition _DispositionOf(
        bool inserted,
        (MediumMessage Message, StatusName Status) stored
    )
    {
        if (inserted)
        {
            return InboxAdmissionDisposition.Winner;
        }

        return stored.Status switch
        {
            StatusName.Succeeded when stored.Message.NextRetryAt is null =>
                InboxAdmissionDisposition.SucceededDuplicate,
            StatusName.Failed when stored.Message.NextRetryAt is null =>
                InboxAdmissionDisposition.TerminalFailedDuplicate,
            _ => InboxAdmissionDisposition.InFlightDuplicate,
        };
    }

    /// <summary>Validates one delivery and draws the ids and key hash its insert binds.</summary>
    private InboxAdmissionRow _PrepareInboxAdmission(
        string name,
        string consumerIdentity,
        string contractVersion,
        MediumMessage message,
        long generation
    )
    {
        var tenantId = InboxAdmissionValidation.Validate(name, consumerIdentity, contractVersion, message, generation);
        var key = new InboxRootKey(
            tenantId is not null,
            tenantId ?? string.Empty,
            message.Origin.Id,
            MessageLaneCompatibility.ToPersistedValue(message.Lane),
            name,
            contractVersion,
            consumerIdentity,
            generation
        );

        return new InboxAdmissionRow(
            message,
            key,
            _CreateInboxKeyHash(key, lifecycleId: null),
            _guidGenerator.Create(),
            _guidGenerator.Create(),
            _ContentOf(message)
        );
    }

    private void _BindInboxAdmission(DbCommand command, string name, InboxAdmissionRow row, long retentionSeconds)
    {
        var headers = row.Message.Origin.Headers;
        _BindInboxRootKey(command, row.Key, row.KeyHash);
        _BindConsumerKeyHash(command, row.Key.ConsumerIdentity);
        _dialect.AddParameter(command, "Id", SqlColumnType.Guid, row.StorageId);
        _BindVersion(command);
        _dialect.AddParameter(command, "Name", _NameType, name);
        _dialect.AddParameter(command, "Content", _ContentType, row.Content);
        _dialect.AddDuration(command, "Grace", Options.RetryPolicy.InitialDispatchGrace);
        _dialect.AddParameter(command, "StatusName", _StatusType, nameof(StatusName.Scheduled));
        _dialect.AddParameter(command, "GenerationIncarnationId", SqlColumnType.Guid, row.IncarnationId);
        _dialect.AddParameter(command, "InboxRetentionSeconds", SqlColumnType.Int64, retentionSeconds);
        _dialect.AddParameter(command, "SequenceKey", _SequenceKeyType, row.Message.SequenceKey);
        // Only a keyed row can park a key.
        _dialect.AddParameter(
            command,
            "ParksKey",
            SqlColumnType.Boolean,
            row.Message is { ParksKey: true, SequenceKey: not null }
        );
        _dialect.AddParameter(command, "CorrelationId", _CorrelationType, StoredCorrelation.CorrelationId(headers));
        _dialect.AddParameter(command, "CausationId", _CorrelationType, StoredCorrelation.CausationId(headers));
        _BindFirstAttemptLease(command, row.Message.FirstAttemptLease);
    }

    /// <summary>One delivery ready to insert: its key, the ids its row takes if it wins, and its stored payload.</summary>
    private sealed record InboxAdmissionRow(
        MediumMessage Message,
        InboxRootKey Key,
        byte[] KeyHash,
        Guid StorageId,
        Guid IncarnationId,
        string Content
    );

    /// <summary>Renders the inbox root admission: an insert that leaves an existing root generation untouched.</summary>
    private string _RenderAdmitInbox()
    {
        // The root key is unique over inbox root generations only (a replay child carries its own lineage), so the
        // insert's conflict target is that partial index, and the insert waits out a concurrent admission of the same
        // key instead of failing on it. The database clock stamps the row and the grace before its first dispatch.
        return _dialect.Render(
            new SqlInsertIfAbsent(
                _receivedTable,
                [new SqlKeyColumn(_t.InboxKeyHash, "InboxKeyHash")],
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
                    _t.ExceptionInfo,
                    _t.TenantPresent,
                    _t.TenantId,
                    _t.ContractIdentity,
                    _t.ContractVersion,
                    _t.ConsumerIdentity,
                    _t.Generation,
                    _t.GenerationIncarnationId,
                    _t.LifecycleId,
                    _t.AttemptId,
                    _t.IsInboxOrphaned,
                    _t.IsCurrentGeneration,
                    _t.IsInboxRecord,
                    _t.InboxRetentionSeconds,
                    _t.ConsumerKeyHash,
                    _t.SequenceKey,
                    _t.ParksKey,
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
                    "NULL",
                    _dialect.ShiftByDuration(SqlDialectTokens.Now, "Grace"),
                    "@StatusName",
                    "@MessageId",
                    "NULL",
                    "@TenantPresent",
                    "@TenantId",
                    "@ContractIdentity",
                    "@ContractVersion",
                    "@ConsumerIdentity",
                    "@Generation",
                    "@GenerationIncarnationId",
                    "@GenerationIncarnationId",
                    $"CASE WHEN @FirstAttempt = 1 THEN {_dialect.NewGuid()} END",
                    _t.False,
                    _t.True,
                    _t.True,
                    "@InboxRetentionSeconds",
                    "@ConsumerKeyHash",
                    "@SequenceKey",
                    "@ParksKey",
                    "@CorrelationId",
                    "@CausationId",
                    SqlDialectTokens.Now,
                    .. _FirstAttemptLeaseValues(),
                ],
                _InboxGenerationColumns(),
                InboxRootPredicate
            )
        );
    }

    /// <summary>The filter of the root-key unique index: inbox root generations, never replay children.</summary>
    private string InboxRootPredicate => $"{_t.IsInboxRecord} = {_t.True} AND {_t.ReplayParentIncarnationId} IS NULL";

    public async ValueTask<bool> IsInboxMessageAdmittedAsync(
        string? tenantId,
        string messageId,
        string messageName,
        string consumerIdentity,
        MessageLane lane,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageId);
        Argument.IsNotNull(messageName);
        Argument.IsNotNull(consumerIdentity);

        // The inbox key hash covers the contract version, which a redelivery failing its contract check cannot supply,
        // so the lookup seeks the identity columns instead. SQL Server's = pads trailing spaces, so the candidates are
        // confirmed ordinally here: an id that differs only by a trailing space is another message.
        var sql = $"""
            SELECT {_t.MessageId},{_t.ConsumerIdentity},{_t.TenantPresent},{_t.TenantId},{_t.ContractIdentity}
            FROM {_receivedTable}
            WHERE {_t.MessageId}=@MessageId AND {_t.ContractIdentity}=@ContractIdentity
              AND {_t.ConsumerIdentity}=@ConsumerIdentity AND {_t.IntentType}=@IntentType
              AND {_t.IsInboxRecord} = {_t.True};
            """;

        return await _storage
            .ReadAsync(
                "messaging.read_inbox_admission",
                sql,
                CommandTimeoutSeconds,
                command =>
                {
                    _dialect.AddParameter(command, "MessageId", _MessageIdType, messageId);
                    _dialect.AddParameter(
                        command,
                        "ContractIdentity",
                        SqlColumnType.KeyText(_NameMaxLength),
                        messageName
                    );
                    _dialect.AddParameter(command, "ConsumerIdentity", _IdentityType, consumerIdentity);
                    _dialect.AddParameter(
                        command,
                        "IntentType",
                        SqlColumnType.Int16,
                        MessageLaneCompatibility.ToPersistedValue(lane)
                    );
                },
                async (reader, token) =>
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var tenantPresent = reader.GetBoolean(2);
                        if (
                            string.Equals(reader.GetString(0), messageId, StringComparison.Ordinal)
                            && string.Equals(reader.GetString(1), consumerIdentity, StringComparison.Ordinal)
                            && string.Equals(reader.GetString(4), messageName, StringComparison.Ordinal)
                            && tenantPresent == (tenantId is not null)
                            && (
                                !tenantPresent || string.Equals(reader.GetString(3), tenantId, StringComparison.Ordinal)
                            )
                        )
                        {
                            return true;
                        }
                    }

                    return false;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>An inbox root generation's logical identity, as the admission and its read-back match it.</summary>
    private sealed record InboxRootKey(
        bool TenantPresent,
        string TenantId,
        string MessageId,
        short IntentType,
        string ContractIdentity,
        string ContractVersion,
        string ConsumerIdentity,
        long Generation
    );

    private void _BindInboxRootKey(DbCommand command, InboxRootKey key, byte[] keyHash)
    {
        _dialect.AddParameter(command, "InboxKeyHash", SqlColumnType.FixedBinary(_Sha256HashLength), keyHash);
        _dialect.AddParameter(command, "TenantPresent", SqlColumnType.Boolean, key.TenantPresent);
        _dialect.AddParameter(command, "TenantId", SqlColumnType.KeyText(_NameMaxLength), key.TenantId);
        _dialect.AddParameter(command, "MessageId", _MessageIdType, key.MessageId);
        _dialect.AddParameter(command, "IntentType", SqlColumnType.Int16, key.IntentType);
        _dialect.AddParameter(command, "ContractIdentity", SqlColumnType.KeyText(_NameMaxLength), key.ContractIdentity);
        _dialect.AddParameter(
            command,
            "ContractVersion",
            SqlColumnType.KeyText(_ContractVersionMaxLength),
            key.ContractVersion
        );
        _dialect.AddParameter(command, "ConsumerIdentity", _IdentityType, key.ConsumerIdentity);
        _dialect.AddParameter(command, "Generation", SqlColumnType.Int64, key.Generation);
    }

    private void _BindConsumerKeyHash(DbCommand command, string consumerIdentity)
    {
        _dialect.AddParameter(
            command,
            "ConsumerKeyHash",
            SqlColumnType.FixedBinary(_Sha256HashLength),
            CreateConsumerKeyHash(consumerIdentity)
        );
    }

    /// <summary>
    /// The SHA-256 of a consumer identity alone, which failure groups key on: SQL Server compares the identity text
    /// with trailing spaces padded away, so a group keyed on the text would merge two consumers.
    /// </summary>
    internal static byte[] CreateConsumerKeyHash(string consumerIdentity)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes(consumerIdentity));
    }

    /// <summary>
    /// The SHA-256 of an inbox generation's identity, which the root-key unique index is built on: the identity's text
    /// columns together are too wide for an index key on every engine. Each value is length-prefixed so no two
    /// identities share a canonical form. A replay child hashes under its lineage, so it never collides with a root.
    /// </summary>
    private static byte[] _CreateInboxKeyHash(InboxRootKey key, Guid? lifecycleId)
    {
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{(key.TenantPresent ? 1 : 0)}:{key.TenantId.Length}:{key.TenantId}{key.MessageId.Length}:{key.MessageId}{key.IntentType}:{key.ContractIdentity.Length}:{key.ContractIdentity}{key.ContractVersion.Length}:{key.ContractVersion}{key.ConsumerIdentity.Length}:{key.ConsumerIdentity}{key.Generation}"
        );
        if (lifecycleId is { } lifecycle)
        {
            canonical = $"replay:{lifecycle:N}:{canonical}";
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }

    /// <summary>
    /// The SHA-256 of a non-inbox received row's identity, which that row's unique index is built on. SQL Server pads
    /// the shorter string before comparing text, under every collation, so a text key would treat ids that differ only
    /// by trailing spaces as one row; the hash keeps every identity byte-exact on every engine. Each value is
    /// length-prefixed, as in the inbox key hash, so no two identities share a canonical form.
    /// </summary>
    internal static byte[] CreateConsumerIdentityHash(string messageId, short intentType, string consumerIdentity)
    {
        const string version = MessagingKeys.StoredVersion;
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{version.Length}:{version}{messageId.Length}:{messageId}{intentType}:{consumerIdentity.Length}:{consumerIdentity}"
        );

        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }

    private static long _ValidateInboxRetention(TimeSpan? retention)
    {
        var value = retention ?? TimeSpan.FromDays(30);
        if (value <= TimeSpan.Zero || value.Ticks % TimeSpan.TicksPerSecond != 0 || value.TotalSeconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retention),
                "Inbox retention must be a positive whole-second duration."
            );
        }

        return checked((int)value.TotalSeconds);
    }

    private async Task<(MediumMessage Message, StatusName Status)?> _ReadInboxGenerationAsync(
        DbConnection connection,
        DbTransaction transaction,
        InboxRootKey key,
        byte[] keyHash,
        Message redelivery,
        CancellationToken cancellationToken
    )
    {
        return await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction,
                _readInboxGenerationSql,
                CommandTimeoutSeconds,
                command => _BindInboxRootKey(command, key, keyHash),
                async (reader, token) =>
                {
                    if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        return ((MediumMessage Message, StatusName Status)?)null;
                    }

                    return _ReadInboxGenerationRow(reader, offset: 0, redelivery, admittedContent: null);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The columns an admission reports for an inbox root generation, in the order
    /// <see cref="_ReadInboxGenerationRow" /> reads them. The winner's insert returns them and a duplicate's read-back
    /// selects them, so both build the generation from one list.
    /// </summary>
    private string[] _InboxGenerationColumns() =>
        [
            _t.Id,
            _t.IntentType,
            _t.Retries,
            _t.InlineAttempts,
            _t.Added,
            _t.ExpiresAt,
            _t.NextRetryAt,
            _t.LeaseGeneration,
            _t.LeaseState,
            _t.StatusName,
            _t.ExceptionInfo,
            _t.TenantPresent,
            _t.TenantId,
            _t.MessageId,
            _t.ContractIdentity,
            _t.ContractVersion,
            _t.ConsumerIdentity,
            _t.Generation,
            _t.GenerationIncarnationId,
            _t.AttemptId,
            _t.IsInboxOrphaned,
            _t.LeaseExpiresAt,
            _t.LeaseHolder,
            _t.LeaseTakeoverCount,
            _t.PreEntryFailures,
        ];

    /// <summary>
    /// Builds an inbox root generation from the current row, whose <see cref="_InboxGenerationColumns" /> start at
    /// <paramref name="offset" />. A winner passes the content it wrote; a duplicate's read-back carries the stored
    /// payload as the column after them.
    /// </summary>
    private (MediumMessage Message, StatusName Status) _ReadInboxGenerationRow(
        DbDataReader reader,
        int offset,
        Message redelivery,
        string? admittedContent
    )
    {
        var lane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(offset + 1));
        var storedTenantPresent = reader.GetBoolean(offset + 11);
        var storedTenant = reader.GetString(offset + 12);
        var storedGeneration = reader.GetInt64(offset + 17);
        var incarnationId = reader.GetGuid(offset + 18);
        // The lease's generation and state sit at 7 and 8, its expiry, holder, and takeovers at 21-23.
        var lease = new RowLeaseSnapshot(
            Convert.ToInt64(reader.GetValue(offset + 7), CultureInfo.InvariantCulture),
            (RowLeaseState)Convert.ToInt16(reader.GetValue(offset + 8), CultureInfo.InvariantCulture),
            reader.IsDBNull(offset + 21) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 21),
            reader.IsDBNull(offset + 22) ? null : reader.GetString(offset + 22),
            Convert.ToInt32(reader.GetValue(offset + 23), CultureInfo.InvariantCulture)
        );
        var attemptId = reader.IsDBNull(offset + 19) ? (Guid?)null : reader.GetGuid(offset + 19);
        var status = Enum.Parse<StatusName>(reader.GetString(offset + 9), ignoreCase: false);
        var isTerminal = status is StatusName.Succeeded or StatusName.Failed && reader.IsDBNull(offset + 6);
        // The winner's row holds exactly the content this admission just wrote in this transaction, so
        // its envelope is this delivery's. A duplicate's row may hold another delivery's payload, so it is
        // read back as stored.
        var content = admittedContent ?? reader.GetString(offset + 25);
        // Terminal duplicates never execute. Their retained payload may be the poison that
        // ended the generation; use this delivery's envelope without rewriting stored evidence.
        var medium = new MediumMessage
        {
            StorageId = reader.GetGuid(offset),
            Origin = admittedContent is not null || isTerminal ? redelivery : _serializer.DeserializeRequired(content),
            Content = content,
            Lane = lane,
            Retries = reader.GetInt32(offset + 2),
            InlineAttempts = reader.GetInt32(offset + 3),
            PreEntryFailures = reader.GetInt32(offset + 24),
            Added = reader.GetFieldValue<DateTimeOffset>(offset + 4),
            ExpiresAt = reader.IsDBNull(offset + 5) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 5),
            NextRetryAt = reader.IsDBNull(offset + 6) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 6),
            Lease = lease,
            ExceptionInfo = reader.IsDBNull(offset + 10) ? null : reader.GetString(offset + 10),
            InboxKey = new InboxKey(
                storedTenantPresent ? storedTenant : null,
                reader.GetString(offset + 13),
                lane,
                reader.GetString(offset + 14),
                reader.GetString(offset + 15),
                reader.GetString(offset + 16),
                storedGeneration
            ),
            InboxGeneration = new InboxGeneration(storedGeneration, incarnationId),
            IsInboxOrphaned = reader.GetBoolean(offset + 20),
        };
        if (attemptId is { } persistedAttempt && lease.State == RowLeaseState.Active)
        {
            medium.InboxAttemptFence = new InboxAttemptFence(
                medium.StorageId,
                lane,
                storedGeneration,
                incarnationId,
                persistedAttempt,
                lease.Generation
            );
        }

        return (medium, status);
    }

    /// <summary>
    /// Renders a duplicate admission's read-back of an inbox root generation by its key, with the stored payload as
    /// the last column. A winner never reads back: its insert returns the row. <paramref name="exceptAdmitted"/> leaves
    /// out the row <c>@Id</c> names, for a batch that sends the read-back before it knows whether the insert won.
    /// </summary>
    private string _RenderReadInboxGeneration(bool exceptAdmitted)
    {
        // The hash seeks the root-key index; the column comparisons make the match exact whatever the hash.
        return $"""
            SELECT {string.Join(',', _InboxGenerationColumns())},{_t.Content}
            FROM {_receivedTable}
            WHERE {_t.InboxKeyHash}=@InboxKeyHash
              AND {_t.TenantPresent}=@TenantPresent AND {_t.TenantId}=@TenantId AND {_t.MessageId}=@MessageId
              AND {_t.IntentType}=@IntentType AND {_t.ContractIdentity}=@ContractIdentity
              AND {_t.ContractVersion}=@ContractVersion AND {_t.ConsumerIdentity}=@ConsumerIdentity
              AND {_t.Generation}=@Generation
              AND {InboxRootPredicate}{(exceptAdmitted ? $" AND {_t.Id}<>@Id" : "")};
            """;
    }
}

#pragma warning restore CA1849
