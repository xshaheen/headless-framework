// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.InMemory;
using Headless.Sql;

namespace Headless.Messaging.Testing;

/// <summary>Seeds and reads the host's primary in-memory, PostgreSQL or SQL Server storage.</summary>
/// <remarks>Reads include all retained versions and generations. Use only against isolated test data.</remarks>
public sealed class MessagingStorageInspector
{
    private readonly IDataStorage _storage;
    private readonly IMessagePublishRequestFactory _requests;

    internal MessagingStorageInspector(IDataStorage storage, IMessagePublishRequestFactory requests)
    {
        _storage = storage;
        _requests = requests;
    }

    /// <summary>
    /// Stores a scheduled row without dispatching it. By default the next retry scan can pick it up immediately.
    /// Returns the seeded state, even if the relay subsequently moves the row.
    /// </summary>
    /// <exception cref="ArgumentException">A held row has an explicit retry time.</exception>
    /// <exception cref="NotSupportedException">The host uses a custom storage provider.</exception>
    public async Task<StoredMessageRow> SeedOutboxAsync<T>(
        Topic<T> topic,
        T? message,
        OutboxSeedOptions? options = null,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        Argument.IsNotNull(topic);
        options ??= new();
        Argument.IsInEnum(options.Lane);
        Argument.IsFalse(
            options.Hold && options.NextRetryAt.HasValue,
            "A held row cannot have a retry time.",
            nameof(options)
        );
        cancellationToken.ThrowIfCancellationRequested();

        var request = _requests.Create(
            topic,
            message,
            new OutboxOptions { MessageId = options.MessageId },
            lane: options.Lane
        );
        var envelope = new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = request.Message,
            Lane = request.Lane,
            Content = string.Empty,
        };

        var stored = _storage switch
        {
            InMemoryDataStorage memory => await memory
                .StorePublishedAsync(request.MessageName, envelope, publishAt: null, prepare, cancellationToken)
                .ConfigureAwait(false),
            RelationalDataStorage relational => await _SeedRelationalAsync(
                    relational,
                    request.MessageName,
                    envelope,
                    prepare,
                    cancellationToken
                )
                .ConfigureAwait(false),
            _ => throw _Unsupported(),
        };

        return new StoredMessageRow
        {
            StorageId = stored.StorageId,
            MessageId = stored.Origin.Id,
            MessageName = request.MessageName,
            Lane = stored.Lane,
            Content = stored.Content,
            AddedAt = stored.Added,
            NextRetryAt = stored.NextRetryAt,
            Status = StatusName.Scheduled,
        };

        void prepare(MediumMessage row)
        {
            // PostgreSQL stores microseconds. Return only instants every provider can round-trip.
            row.Added = options.AddedAt?.ToUniversalTime().Floor(TimeSpan.FromMicroseconds(1)) ?? row.Added;
            row.NextRetryAt = options.Hold
                ? null
                : options.NextRetryAt?.ToUniversalTime().Floor(TimeSpan.FromMicroseconds(1)) ?? row.Added;
        }
    }

    /// <summary>Reads every published row with this exact message id, in no particular order.</summary>
    /// <exception cref="ArgumentException">The message id is missing or blank.</exception>
    /// <exception cref="NotSupportedException">The host uses a custom storage provider.</exception>
    public Task<IReadOnlyList<StoredMessageRow>> GetPublishedAsync(
        string messageId,
        CancellationToken cancellationToken = default
    ) => _ReadAsync(MessageType.Publish, messageId, cancellationToken);

    /// <summary>Reads all consumers and retained generations for this exact message id, in no particular order.</summary>
    /// <exception cref="ArgumentException">The message id is missing or blank.</exception>
    /// <exception cref="NotSupportedException">The host uses a custom storage provider.</exception>
    public Task<IReadOnlyList<StoredMessageRow>> GetReceivedAsync(
        string messageId,
        CancellationToken cancellationToken = default
    ) => _ReadAsync(MessageType.Subscribe, messageId, cancellationToken);

    private async Task<IReadOnlyList<StoredMessageRow>> _ReadAsync(
        MessageType type,
        string messageId,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(messageId);
        cancellationToken.ThrowIfCancellationRequested();
        var query = new MessageListQuery { MessageType = type, MessageId = messageId };
        return _storage switch
        {
            InMemoryDataStorage memory when type == MessageType.Subscribe => memory.ReadReceived(rows =>
                _ReadMemory(rows, query, cancellationToken)
            ),
            InMemoryDataStorage memory => _ReadMemory(memory.PublishedMessages.Values, query, cancellationToken),
            RelationalDataStorage relational => await _ReadRelationalAsync(relational, query, cancellationToken)
                .ConfigureAwait(false),
            _ => throw _Unsupported(),
        };
    }

    private static List<StoredMessageRow> _ReadMemory(
        IEnumerable<MemoryMessage> rows,
        MessageListQuery query,
        CancellationToken cancellationToken
    )
    {
        var result = new List<StoredMessageRow>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (row)
            {
                if (!InMemoryMessageFilter.Matches(row, query))
                {
                    continue;
                }

                result.Add(
                    new StoredMessageRow
                    {
                        StorageId = row.StorageId,
                        MessageId = row.Origin.Id,
                        MessageName = row.Name,
                        Lane = row.Lane,
                        Content = row.Content,
                        Status = row.StatusName,
                        AddedAt = row.Added,
                        NextRetryAt = row.NextRetryAt,
                        ConsumerIdentity = row.ConsumerIdentity,
                        Generation = row.InboxGeneration?.Number,
                        IncarnationId = row.InboxGeneration?.IncarnationId,
                        ReplayParentIncarnationId = row.ReplayParentIncarnationId,
                        IsCurrentGeneration = row.InboxGeneration is null ? null : row.IsCurrentGeneration,
                    }
                );
            }
        }

        return result;
    }

    private static async Task<MediumMessage> _SeedRelationalAsync(
        RelationalDataStorage storage,
        string name,
        MediumMessage envelope,
        Action<MediumMessage> prepare,
        CancellationToken cancellationToken
    )
    {
        // Keep the insert and timing overrides invisible to retry pickup until both succeed.
        var (database, t, timeout) = storage.GetRelationalContext();
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var row = await storage.StoreMessageAsync(name, envelope, transaction, cancellationToken).ConfigureAwait(false);
        prepare(row);
        var dialect = database.Dialect;
        var count = await RelationalCommand
            .ExecuteNonQueryAsync(
                connection,
                transaction,
                $"UPDATE {t.Published} SET {t.Added}=@Added, {t.NextRetryAt}=@Due WHERE {t.Id}=@Id",
                timeout,
                command =>
                {
                    dialect.AddParameter(command, "Added", SqlColumnType.Timestamp, row.Added);
                    dialect.AddParameter(command, "Due", SqlColumnType.Timestamp, row.NextRetryAt);
                    dialect.AddParameter(command, "Id", SqlColumnType.Guid, row.StorageId);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        if (count != 1)
        {
            throw new InvalidOperationException("The inserted outbox row could not be updated.");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    private static async Task<List<StoredMessageRow>> _ReadRelationalAsync(
        RelationalDataStorage storage,
        MessageListQuery query,
        CancellationToken cancellationToken
    )
    {
        var (database, t, timeout) = storage.GetRelationalContext();
        var received = query.MessageType == MessageType.Subscribe;
        var table = received ? t.Received : t.Published;
        var extra = received
            ? $",{t.ConsumerIdentity},{t.Generation},{t.GenerationIncarnationId},{t.ReplayParentIncarnationId},{t.IsCurrentGeneration}"
            : "";
        var (where, bind) = RelationalMessageFilter.Build(t, database.Dialect, query);
        var sql = $"""
            SELECT {t.Id},{t.MessageId},{t.Name},{t.IntentType},{t.Content},{t.StatusName},{t.Added},{t.NextRetryAt}{extra}
            FROM {table} WHERE {where}
            """;
        await using var connection = database.CreateConnection();
        return await RelationalCommand
            .ExecuteReaderAsync(
                connection,
                transaction: null,
                sql,
                timeout,
                bind,
                async (reader, token) =>
                {
                    var rows = new List<StoredMessageRow>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        // The published id column can inherit a case-insensitive database collation.
                        if (!string.Equals(reader.GetString(1), query.MessageId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var generation = received && !await reader.IsDBNullAsync(10, token).ConfigureAwait(false);
                        rows.Add(
                            new StoredMessageRow
                            {
                                StorageId = reader.GetGuid(0),
                                MessageId = reader.GetString(1),
                                MessageName = reader.GetString(2),
                                Lane = MessageLaneCompatibility.FromPersistedValue(reader.GetInt16(3)),
                                Content = await reader.IsDBNullAsync(4, token).ConfigureAwait(false)
                                    ? null
                                    : reader.GetString(4),
                                Status = Enum.Parse<StatusName>(reader.GetString(5)),
                                AddedAt = await reader
                                    .GetFieldValueAsync<DateTimeOffset>(6, token)
                                    .ConfigureAwait(false),
                                NextRetryAt = await reader.IsDBNullAsync(7, token).ConfigureAwait(false)
                                    ? null
                                    : await reader.GetFieldValueAsync<DateTimeOffset>(7, token).ConfigureAwait(false),
                                ConsumerIdentity = received ? reader.GetString(8) : null,
                                Generation = generation ? reader.GetInt64(9) : null,
                                IncarnationId = generation ? reader.GetGuid(10) : null,
                                ReplayParentIncarnationId =
                                    generation && !await reader.IsDBNullAsync(11, token).ConfigureAwait(false)
                                        ? reader.GetGuid(11)
                                        : null,
                                IsCurrentGeneration = generation ? reader.GetBoolean(12) : null,
                            }
                        );
                    }

                    return rows;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private NotSupportedException _Unsupported() =>
        new($"Storage inspection does not support '{_storage.GetType().Name}'.");
}
