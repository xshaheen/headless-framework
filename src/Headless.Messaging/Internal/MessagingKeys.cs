// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Messaging.Persistence;
using Headless.UnitOfWork;

namespace Headless.Messaging.Internal;

internal static class MessagingKeys
{
    /// <summary>Keyed-DI service key for messaging's isolated <see cref="Headless.DistributedLocks.IDistributedLock"/>.</summary>
    public const string LockProvider = "headless.messaging";

    /// <summary>
    /// The value every storage writes to the version column of a published or received row, filters its reads by, and
    /// hashes into the stored consumer identity. It is also part of the sequential-intake lock name. Stored rows and
    /// running hosts of an earlier release carry it, so changing it hides their rows and splits a sequential consumer.
    /// </summary>
    public const string StoredVersion = "v1";

    /// <summary>
    /// Builds the lock resource name for the published-retry pickup loop of the primary storage.
    /// <paramref name="storageKey"/> comes from <see cref="StorageKey"/>, so only hosts that poll the same tables share
    /// the name.
    /// </summary>
    public static string PublishRetryResource(MessageLane lane, string storageKey)
    {
        return $"messaging.publish-retry-{_LaneSegment(lane)}-{storageKey}";
    }

    /// <summary>
    /// Builds the lock resource name for the published-retry pickup loop of one additional outbox. It stays apart from
    /// the name of the service whose primary storage is that same database, so neither relay waits for the other.
    /// </summary>
    public static string OutboxPublishRetryResource(MessageLane lane, string storageKey)
    {
        return $"messaging.publish-retry-{_LaneSegment(lane)}-outbox-{storageKey}";
    }

    /// <summary>Builds the lock resource name for the received-retry pickup loop of the primary storage.</summary>
    public static string ReceiveRetryResource(MessageLane lane, string storageKey)
    {
        return $"messaging.receive-retry-{_LaneSegment(lane)}-{storageKey}";
    }

    /// <summary>
    /// A short key for the tables a storage polls. A relational storage derives it from its connection type, hosts,
    /// database, and schema, so replicas of one service agree on it without any configuration. Two replicas that spell
    /// the host differently take separate locks, which costs duplicate polling but not correctness, because the per-row
    /// lease is what fences a row.
    /// </summary>
    /// <remarks>
    /// A storage that names no database (in-memory, an application's own storage, or a connection string without a host
    /// or database) gets a new key on every call: a shared name would let unrelated services block each other, while a
    /// key of its own costs at most the same duplicate polling.
    /// </remarks>
    public static string StorageKey(IDataStorage? storage)
    {
        if (storage is IRelationalOutboxStorage relational)
        {
            using var connection = relational.CreateIdentityConnection();
            var hosts = RelationalDatabaseIdentity.GetDataSources(connection);

            if (hosts.Count > 0 && !string.IsNullOrEmpty(connection.Database))
            {
                var identity = string.Join(
                    '|',
                    connection.GetType().FullName,
                    string.Join(',', hosts.Order(StringComparer.Ordinal)),
                    connection.Database,
                    relational.Schema
                );

                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 8));
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Builds the lock resource name whose holder is the one host that takes in a sequential consumer subscription's
    /// deliveries. It names the lane and the subscription (the consumer identity on the Bus lane, the message name on
    /// the Queue lane).
    /// </summary>
    /// <remarks>
    /// The name is the same one the earlier releases build, because two hosts that disagree on it would both take in
    /// one sequential subscription while a deployment replaces the old hosts.
    /// </remarks>
    public static string SequentialIntakeResource(MessageLane lane, string subscriptionName)
    {
        return $"messaging.sequential-intake-{_LaneSegment(lane)}-{StoredVersion}-{subscriptionName}";
    }

    private static string _LaneSegment(MessageLane lane)
    {
        return lane switch
        {
            MessageLane.Bus => "bus",
            MessageLane.Queue => "queue",
            _ => throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Unsupported messaging lane '{(short)lane}'.")
            ),
        };
    }
}
