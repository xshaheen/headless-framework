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
        var storageId = _guidGenerator.Create();
        var incarnationId = _guidGenerator.Create();
        var content = _ContentOf(message);
        var retentionSeconds = _ValidateInboxRetention(inboxRetention);
        var keyHash = _CreateInboxKeyHash(key, lifecycleId: null);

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
                                command =>
                                {
                                    _BindInboxRootKey(command, key, keyHash);
                                    _BindConsumerKeyHash(command, key.ConsumerIdentity);
                                    _dialect.AddParameter(command, "Id", SqlColumnType.Guid, storageId);
                                    _BindVersion(command);
                                    _dialect.AddParameter(command, "Name", _NameType, name);
                                    _dialect.AddParameter(command, "Content", _ContentType, content);
                                    _dialect.AddDuration(command, "Grace", Options.RetryPolicy.InitialDispatchGrace);
                                    _dialect.AddParameter(
                                        command,
                                        "StatusName",
                                        _StatusType,
                                        nameof(StatusName.Scheduled)
                                    );
                                    _dialect.AddParameter(
                                        command,
                                        "GenerationIncarnationId",
                                        SqlColumnType.Guid,
                                        incarnationId
                                    );
                                    _dialect.AddParameter(
                                        command,
                                        "InboxRetentionSeconds",
                                        SqlColumnType.Int64,
                                        retentionSeconds
                                    );
                                    _dialect.AddParameter(
                                        command,
                                        "SequenceKey",
                                        _SequenceKeyType,
                                        message.SequenceKey
                                    );
                                    _dialect.AddParameter(
                                        command,
                                        "CorrelationId",
                                        _CorrelationType,
                                        StoredCorrelation.CorrelationId(message.Origin.Headers)
                                    );
                                    _dialect.AddParameter(
                                        command,
                                        "CausationId",
                                        _CorrelationType,
                                        StoredCorrelation.CausationId(message.Origin.Headers)
                                    );
                                    _BindFirstAttemptLease(command, message.FirstAttemptLease);
                                },
                                async (reader, token) =>
                                    await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetBoolean(0)
                                        // The winner's row comes back from the insert itself, after the applied flag.
                                        ? _ReadInboxGenerationRow(reader, offset: 1, message.Origin, content)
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
                        var row = await _ReadInboxGenerationAsync(
                                connection,
                                transaction,
                                key,
                                keyHash,
                                message.Origin,
                                ct
                            )
                            .ConfigureAwait(false);

                        if (row is { } existing)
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

        var disposition = inserted
            ? InboxAdmissionDisposition.Winner
            : stored.Status switch
            {
                StatusName.Succeeded when stored.Message.NextRetryAt is null =>
                    InboxAdmissionDisposition.SucceededDuplicate,
                StatusName.Failed when stored.Message.NextRetryAt is null =>
                    InboxAdmissionDisposition.TerminalFailedDuplicate,
                _ => InboxAdmissionDisposition.InFlightDuplicate,
            };

        return new InboxAdmissionResult(disposition, stored.Message);
    }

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
    /// the last column. A winner never reads back: its insert returns the row.
    /// </summary>
    private string _RenderReadInboxGeneration()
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
              AND {InboxRootPredicate};
            """;
    }
}

#pragma warning restore CA1849
