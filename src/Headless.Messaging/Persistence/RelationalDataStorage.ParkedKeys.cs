// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Sql;

namespace Headless.Messaging.Persistence;

#pragma warning disable CA1849 // Buffered row reads cannot add blocking I/O.

internal sealed partial class RelationalDataStorage
{
    /// <summary>
    /// The most rows one wake statement updates, which keeps it under the 5,000 locks at which SQL Server escalates a
    /// statement to a lock on the whole received table.
    /// </summary>
    internal int WakeBatchSizeForTest { get; set; } = 1000;

    public async ValueTask<IndexPage<ParkedKeyView>> QueryParkedKeysAsync(
        ParkedKeyQuery query,
        OperatorAuthorizationContext authorization,
        CancellationToken cancellationToken = default
    )
    {
        authorization.ValidateRead();
        var page = Math.Max(query.CurrentPage, 0);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        if (!_holdsReceived)
        {
            return new IndexPage<ParkedKeyView>([], page, pageSize, 0);
        }

        var consumer = string.IsNullOrEmpty(query.ConsumerIdentity)
            ? ""
            : RelationalMessageFilter.ExactText(_t.ConsumerIdentity, "ConsumerIdentity");

        void bind(DbCommand command)
        {
            RelationalMessageFilter.BindExactText(
                _dialect,
                command,
                "ConsumerIdentity",
                query.ConsumerIdentity,
                SqlColumnType.KeyText(_NameMaxLength)
            );
        }

        var columns =
            $"{_t.Id},{_t.GenerationIncarnationId},{_t.StatusName},{_t.ConsumerIdentity},{_t.IntentType},{_t.Name},{_t.MessageId},{_t.TenantPresent},{_t.TenantId},{_t.TerminalAt},{_t.Added},{_t.Version},{_t.SequenceKey}";
        var holders = RelationalParkedKeys.Holders(_t, _receivedTable, columns, consumer);

        var total = await _storage
            .CountAsync(
                "messaging.count_parked_keys",
                $"SELECT COUNT(*) FROM ({holders}) h;",
                CommandTimeoutSeconds,
                bind,
                cancellationToken
            )
            .ConfigureAwait(false);

        var items = await _storage
            .ReadAsync(
                "messaging.list_parked_keys",
                $"""
                SELECT h.{_t.Id},h.{_t.GenerationIncarnationId},h.{_t.StatusName},h.{_t.ConsumerIdentity},h.{_t.IntentType},h.{_t.Name},
                       h.{_t.MessageId},h.{_t.TenantPresent},h.{_t.TenantId},h.{_t.TerminalAt},
                       {RelationalParkedKeys.WaitingBehind(_t, _receivedTable, "h")}
                FROM ({holders}) h
                ORDER BY COALESCE(h.{_t.TerminalAt}, h.{_t.Added}), h.{_t.Id}
                {_dialect.Limit("Limit", "Offset")};
                """,
                CommandTimeoutSeconds,
                command =>
                {
                    bind(command);
                    _dialect.AddParameter(command, "Offset", SqlColumnType.Int64, (long)page * pageSize);
                    _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, pageSize);
                },
                static async (reader, ct) =>
                {
                    var views = new List<ParkedKeyView>();
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        views.Add(
                            new ParkedKeyView
                            {
                                StorageId = reader.GetGuid(0),
                                IncarnationId = reader.GetGuid(1),
                                Status = Enum.Parse<StatusName>(reader.GetString(2)),
                                ConsumerIdentity = reader.GetString(3),
                                Lane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(4)),
                                MessageName = reader.GetString(5),
                                MessageId = reader.GetString(6),
                                TenantId = reader.GetBoolean(7) ? reader.GetString(8) : null,
                                FailedAt = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                                ParkedMessages = Convert.ToInt64(
                                    reader.GetValue(10),
                                    System.Globalization.CultureInfo.InvariantCulture
                                ),
                            }
                        );
                    }

                    return views;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new IndexPage<ParkedKeyView>(items, page, pageSize, checked((int)total));
    }

    /// <summary>
    /// Takes the lock of the key the generation holds, if it holds one, before the operation locks the generation's
    /// row. Admission and the block check take the same lock before they touch the key's rows, so taking it second
    /// here could deadlock with them.
    /// </summary>
    private async Task _LockKeyOfGenerationAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid incarnationId,
        CancellationToken cancellationToken
    )
    {
        var key = await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction,
                $"SELECT {_t.Version},{_t.ConsumerIdentity},{_t.SequenceKey} FROM {_receivedTable} WHERE {_t.GenerationIncarnationId}=@IncarnationId AND {_t.IsInboxRecord} = {_t.True} AND {_t.SequenceKey} IS NOT NULL;",
                CommandTimeoutSeconds,
                command => _dialect.AddParameter(command, "IncarnationId", SqlColumnType.Guid, incarnationId),
                static async (reader, ct) =>
                    await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? (reader.GetString(0), reader.GetString(1), reader.GetString(2))
                        : ((string Version, string ConsumerIdentity, string SequenceKey)?)null,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (key is var (version, consumerIdentity, sequenceKey))
        {
            await _LockSequenceKeyAsync(
                    connection,
                    transaction,
                    version,
                    consumerIdentity,
                    sequenceKey,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Clears the key a row holds and starts its retention. A row that holds no key keeps the expiry it has.
    /// </summary>
    private string _ReleaseKeyAssignments()
    {
        return $"{_t.EffectiveExpiresAt}=CASE WHEN {_t.SequenceKey} IS NOT NULL THEN {_dialect.ShiftBySeconds(SqlDialectTokens.Now, _t.InboxRetentionSeconds)} ELSE {_t.EffectiveExpiresAt} END,{_t.SequenceKey}=NULL";
    }

    private string _RenderDiscard()
    {
        // The status, due time, and lease change only for an unfinished replay that lost its consumer. On a row that
        // already failed they rewrite what it holds.
        return $"UPDATE {_receivedTable} SET {_t.StatusName}='{nameof(StatusName.Failed)}',{_t.NextRetryAt}=NULL,{_t.TerminalAt}=COALESCE({_t.TerminalAt},{SqlDialectTokens.Now}),{_ReleaseKeyAssignments()},{_t.StampChange} WHERE {_t.GenerationIncarnationId}=@IncarnationId;";
    }

    /// <summary>
    /// Makes the rows waiting behind <paramref name="released"/> due now. The caller's transaction holds the key's lock,
    /// so no row of the key can be put off for the parked key again in between.
    /// </summary>
    private async Task _WakeRowsBehindAsync(
        DbConnection connection,
        DbTransaction transaction,
        InboxOperationRow released,
        CancellationToken cancellationToken
    )
    {
        if (released.SequenceKey is null)
        {
            return;
        }

        // A row due within the dispatch grace is left alone: it may be a fresh row still queued in some host, and it
        // falls due on its own as soon. The rows a batch wakes no longer match, so each batch takes the next ones.
        var place = $"COALESCE({_t.SequencePosition},{_t.SequenceNo})";
        var sql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {_receivedTable} SET {_t.NextRetryAt}={SqlDialectTokens.Now},{_t.StampChange}
                WHERE {_t.Id} IN (
                    SELECT {_t.Id} FROM {_receivedTable}
                    WHERE {_t.Version} = @Version AND {_t.ConsumerIdentity} = @ConsumerIdentity
                      AND {_t.SequenceKey} = @SequenceKey AND {_t.SequenceKey} IS NOT NULL
                      AND {place} > @SequencePlace AND {_terminalGuard} AND NOT {_t.LeaseLive}
                      AND {_t.NextRetryAt} > {_dialect.ShiftByDuration(SqlDialectTokens.Now, "Grace")}
                    ORDER BY {_t.Id}
                    {_dialect.Limit("Limit")}
                );
                """
            )
        );

        var batchSize = WakeBatchSizeForTest;
        int woken;
        do
        {
            woken = await RelationalCommand
                .ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    sql,
                    CommandTimeoutSeconds,
                    command =>
                    {
                        _dialect.AddParameter(
                            command,
                            "Version",
                            SqlColumnType.Text(_VersionMaxLength),
                            released.Version
                        );
                        _dialect.AddParameter(command, "ConsumerIdentity", _IdentityType, released.ConsumerIdentity);
                        _dialect.AddParameter(command, "SequenceKey", _SequenceKeyType, released.SequenceKey);
                        _dialect.AddParameter(command, "SequencePlace", SqlColumnType.Int64, released.SequencePlace);
                        _dialect.AddDuration(command, "Grace", Options.RetryPolicy.InitialDispatchGrace);
                        _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, batchSize);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        } while (woken == batchSize);
    }
}

#pragma warning restore CA1849
