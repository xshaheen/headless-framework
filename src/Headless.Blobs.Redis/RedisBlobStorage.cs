// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Checks;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using StackExchange.Redis;

namespace Headless.Blobs.Redis;

/// <summary>
/// <see cref="IBlobStorage"/> implementation backed by Redis hashes.
/// </summary>
/// <remarks>
/// Each container maps to two Redis hashes: a content hash (<c>{container}/</c>) holding the raw blob bytes and an
/// info hash (<c>blob-info/{container}/</c>) holding the serialized <see cref="BlobInfo"/> (created/modified/size and
/// metadata) for the same field name. Every operation routes its <see cref="BlobLocation"/> / <see cref="BlobQuery"/>
/// through <see cref="BlobLocationResolver"/> so the backend (container, key) is validated and normalized in one place.
/// Both keys carry the container as a Redis hash tag, so they share one Redis Cluster slot. All mutating operations
/// (upload, delete, move, copy) use Lua scripts so the two hashes stay consistent. A move or copy between containers
/// whose hashes sit in different cluster slots cannot run as one script, so it reads the source in one script and
/// writes the destination in another; a cross-slot move is therefore copy-then-delete, not atomic. A Polly
/// retry pipeline retries transient <see cref="RedisConnectionException"/>/timeout errors with exponential back-off and
/// jitter. Move, delete, and the destination write of a cross-slot move retry only a command the client never sent,
/// because a re-run over their own effect would report the wrong outcome.
/// <para>
/// Container/bucket lifecycle is not part of this data-plane contract — it lives on the separately-registered
/// <see cref="IBlobContainerManager"/> capability (<see cref="RedisBlobContainerManager"/>). Redis has no real
/// container: the backing hash is created lazily on the first write, so an upload never has to create a container and
/// always succeeds.
/// </para>
/// <para>
/// Redis blob storage is appropriate for small or ephemeral blobs. Uploads that exceed
/// <see cref="RedisBlobStorageOptions.MaxBlobSizeBytes"/> throw <see cref="ArgumentException"/>.
/// </para>
/// </remarks>
internal sealed class RedisBlobStorage : IBlobStorage, IStorageJsonOptionsSource
{
    private readonly ILogger _logger;
    private readonly ISerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly RedisBlobStorageOptions _options;
    private readonly ResiliencePipeline _retryPipeline;
    private readonly ResiliencePipeline _unsentOnlyRetryPipeline;
    private readonly IBlobNamingNormalizer _normalizer;

    // Server-page hint for the internal full-scan loops (delete-all). The public ListAsync uses BlobQuery.PageSize.
    private const int _ScanBatchSize = 1000;

    // Chunk size for batched Lua deletes so each EVALSHA stays well within Lua's stack/unpack limits while
    // collapsing N per-key round-trips into ceil(N / 500).
    private const int _DeleteBatchSize = 500;

    // Lua script for atomic move: rejects an occupied destination, else copies blob+info then deletes source.
    // KEYS[1] = source blob hash, KEYS[2] = source info hash
    // KEYS[3] = dest blob hash, KEYS[4] = dest info hash
    // ARGV[1] = source field name, ARGV[2] = dest field name
    // Returns 1 on success, 0 when the source does not exist, -1 when the destination is occupied (never overwrites).
    private const string _MoveScript = """
        local blobData = redis.call('HGET', KEYS[1], ARGV[1])
        local infoData = redis.call('HGET', KEYS[2], ARGV[1])
        if not blobData then return 0 end
        if redis.call('HEXISTS', KEYS[3], ARGV[2]) == 1 then return -1 end
        redis.call('HSET', KEYS[3], ARGV[2], blobData)
        redis.call('HSET', KEYS[4], ARGV[2], infoData)
        redis.call('HDEL', KEYS[1], ARGV[1])
        redis.call('HDEL', KEYS[2], ARGV[1])
        return 1
        """;

    // Lua script for atomic copy: copies blob+info without deleting source.
    // KEYS[1] = source blob hash, KEYS[2] = source info hash
    // KEYS[3] = dest blob hash, KEYS[4] = dest info hash
    // ARGV[1] = source field name, ARGV[2] = dest field name
    private const string _CopyScript = """
        local blobData = redis.call('HGET', KEYS[1], ARGV[1])
        local infoData = redis.call('HGET', KEYS[2], ARGV[1])
        if not blobData then return 0 end
        redis.call('HSET', KEYS[3], ARGV[2], blobData)
        redis.call('HSET', KEYS[4], ARGV[2], infoData)
        return 1
        """;

    // Lua script for atomic upload: writes blob data and metadata atomically.
    // KEYS[1] = blob hash, KEYS[2] = info hash
    // ARGV[1] = field name, ARGV[2] = blob data, ARGV[3] = info data
    private const string _UploadScript = """
        redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
        redis.call('HSET', KEYS[2], ARGV[1], ARGV[3])
        return 1
        """;

    // Lua script for atomic delete: deletes blob data and metadata atomically.
    // KEYS[1] = blob hash, KEYS[2] = info hash
    // ARGV[1] = field name
    // Returns 1 if either was deleted (handles orphaned data cleanup), 0 if neither existed.
    private const string _DeleteScript = """
        local blobDeleted = redis.call('HDEL', KEYS[1], ARGV[1])
        local infoDeleted = redis.call('HDEL', KEYS[2], ARGV[1])
        if blobDeleted == 1 or infoDeleted == 1 then return 1 end
        return 0
        """;

    // Lua script for batched atomic delete: deletes all ARGV fields from blob and info hashes in one round-trip.
    // KEYS[1] = blob hash, KEYS[2] = info hash
    // ARGV[1..N] = field names
    // Returns an array of N integers (1 if either blob or info existed for that field, 0 otherwise).
    private const string _BatchDeleteScript = """
        local results = {}
        for i = 1, #ARGV do
            local blobDeleted = redis.call('HDEL', KEYS[1], ARGV[i])
            local infoDeleted = redis.call('HDEL', KEYS[2], ARGV[i])
            if blobDeleted == 1 or infoDeleted == 1 then
                results[i] = 1
            else
                results[i] = 0
            end
        end
        return results
        """;

    // Lua script for the source half of a cross-slot move/copy: reads blob+info in one consistent snapshot.
    // KEYS[1] = source blob hash, KEYS[2] = source info hash; ARGV[1] = source field name.
    // Returns nil when the source does not exist, else { blobData, infoData-or-nil }.
    private const string _ReadScript = """
        local blobData = redis.call('HGET', KEYS[1], ARGV[1])
        if not blobData then return nil end
        return { blobData, redis.call('HGET', KEYS[2], ARGV[1]) }
        """;

    // Lua script for the destination half of a cross-slot move/copy.
    // KEYS[1] = dest blob hash, KEYS[2] = dest info hash
    // ARGV[1] = dest field name, ARGV[2] = blob data, ARGV[3] = info data ('' when the source had none),
    // ARGV[4] = '1' to refuse an occupied destination (move), '0' to overwrite (copy).
    // Returns 1 on success, -1 when the destination is occupied and ARGV[4] is '1'.
    private const string _WriteScript = """
        if ARGV[4] == '1' and redis.call('HEXISTS', KEYS[1], ARGV[1]) == 1 then return -1 end
        redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
        if ARGV[3] == '' then
            redis.call('HDEL', KEYS[2], ARGV[1])
        else
            redis.call('HSET', KEYS[2], ARGV[1], ARGV[3])
        end
        return 1
        """;

    // Lua HSCAN so the scan is routed by the hash key (cluster-safe) and we get explicit, single-page cursor control.
    // KEYS[1] = info hash; ARGV[1] = cursor, ARGV[2] = MATCH pattern, ARGV[3] = COUNT hint.
    private const string _HashScanScript =
        "return redis.call('HSCAN', KEYS[1], ARGV[1], 'MATCH', ARGV[2], 'COUNT', ARGV[3])";

    /// <summary>The Redis database obtained from the configured <see cref="IConnectionMultiplexer"/>.</summary>
    /// <remarks>
    /// Captured once (Headless.Caching.Redis's convention): GetDatabase allocates a wrapper per call, and this
    /// property sat on every blob operation.
    /// </remarks>
    private IDatabase Database { get; init; }

    // Redis has no physical container: the backing hash is created lazily by the first write (see type remarks).
    public bool RequiresContainerProvisioning => false;

    public JsonSerializerOptions StorageJsonOptions { get; init; } = JsonConstants.DefaultStorageJsonOptions;

    public RedisBlobStorage(
        IOptions<RedisBlobStorageOptions> optionsAccessor,
        IJsonSerializer defaultSerializer,
        IBlobNamingNormalizer normalizer,
        TimeProvider? timeProvider = null
    )
    {
        _options = optionsAccessor.Value;
        _logger = _options.LoggerFactory?.CreateLogger(typeof(RedisBlobStorage)) ?? NullLogger.Instance;
        _serializer = _options.Serializer ?? defaultSerializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _normalizer = normalizer;
        Database = _options.ConnectionMultiplexer.GetDatabase();

        _retryPipeline = _BuildRetryPipeline(
            _logger,
            new PredicateBuilder()
                .Handle<RedisConnectionException>()
                .Handle<RedisTimeoutException>()
                .Handle<TimeoutException>()
        );

        // A timeout or a dropped connection after the command was sent says nothing about whether the script
        // ran. Move, refuse-occupied write, and delete answer differently when re-run over their own effect (a moved
        // blob reads as "source missing", a written destination as "occupied", a deleted blob as "not found"), so they
        // retry only a command the client never sent.
        _unsentOnlyRetryPipeline = _BuildRetryPipeline(
            _logger,
            new PredicateBuilder()
                .Handle<RedisConnectionException>(e => _WasNeverSent(e.CommandStatus))
                .Handle<RedisTimeoutException>(e => _WasNeverSent(e.Commandstatus))
        );
    }

    private static bool _WasNeverSent(CommandStatus status)
    {
        return status is CommandStatus.WaitingToBeSent or CommandStatus.WaitingInBacklog;
    }

    private static ResiliencePipeline _BuildRetryPipeline(ILogger logger, PredicateBuilder<object> shouldHandle)
    {
        return new ResiliencePipelineBuilder()
            .AddRetry(
                new RetryStrategyOptions
                {
                    ShouldHandle = shouldHandle,
                    MaxRetryAttempts = 3,
                    BackoffType = DelayBackoffType.Exponential,
                    Delay = TimeSpan.FromMilliseconds(50),
                    MaxDelay = TimeSpan.FromMilliseconds(500),
                    UseJitter = true,
                    OnRetry = args =>
                    {
                        logger.LogRedisRetry(args.AttemptNumber + 1, args.RetryDelay, args.Outcome.Exception);

                        return default;
                    },
                }
            )
            .Build();
    }

    #region Upload

    public async ValueTask UploadAsync(
        BlobLocation location,
        Stream content,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(content);

        var (blobsHash, infoHash, key) = _Resolve(location);

        try
        {
            var database = Database;

            // Validate size limit for seekable streams up-front (cheap; non-seekable is enforced while copying).
            if (_options.MaxBlobSizeBytes > 0 && content.CanSeek && content.Length > _options.MaxBlobSizeBytes)
            {
                throw new ArgumentException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Blob exceeds maximum size of {_options.MaxBlobSizeBytes} bytes. Redis blob storage is intended for small/ephemeral blobs only."
                    ),
                    nameof(content)
                );
            }

            // Rewind seekable streams so the full payload is captured.
            if (content.CanSeek && content.Position != 0)
            {
                _logger.LogStreamPositionReset(content.Position, key);
                content.Seek(0, SeekOrigin.Begin);
            }

            ReadOnlyMemory<byte> blobData;
            long fileSize;

            if (content.CanSeek && content.Length <= int.MaxValue)
            {
                // Right-size from Length (already validated against the cap above): a single exact-size read
                // instead of MemoryStream growth copies plus a final exact-size copy.
                var length = (int)content.Length;
                var buffer = new byte[length];

                var filled = 0;

                while (filled < length)
                {
                    var read = await content
                        .ReadAsync(buffer.AsMemory(filled), cancellationToken)
                        .ConfigureAwait(false);

                    if (read == 0)
                    {
                        break;
                    }

                    filled += read;
                }

                // A stream that ends before Length bytes stores what it actually yielded (the buffered path
                // below has the same tolerance for streams whose Length over-reports).
                blobData = buffer.AsMemory(0, filled);
                fileSize = filled;
            }
            else
            {
                await using var memory = new MemoryStream();
                await _CopyWithSizeLimitAsync(content, memory, cancellationToken).ConfigureAwait(false);
                fileSize = memory.Length;

                if (!memory.TryGetBuffer(out var blobSegment))
                {
                    throw new InvalidOperationException("Failed to get buffer from MemoryStream");
                }

                // Pass the stream's own buffer through instead of an exact-size copy, which doubled peak memory per
                // upload. Disposing a MemoryStream leaves its array intact, so the segment stays readable below.
                blobData = blobSegment.AsMemory();
            }

            var now = _timeProvider.GetUtcNow();

            var blobInfo = new BlobInfo
            {
                BlobKey = key,
                Created = now,
                Modified = now,
                Size = fileSize,
                Metadata = metadata,
            };

            // Serialize the small metadata payload through the buffer-first serializer's pooled-buffer path.
            var infoData = _serializer.SerializeToBytes(blobInfo)!;

            // Atomic upload via Lua so content and info never diverge.
            await _retryPipeline
                .ExecuteAsync(
                    async _ =>
                        await database
                            .ScriptEvaluateAsync(_UploadScript, [blobsHash, infoHash], [key, blobData, infoData])
                            .ConfigureAwait(false),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogErrorSavingBlob(e, key, e.Message);

            throw;
        }
    }

    #endregion

    #region Bulk Upload

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
        string container,
        IReadOnlyCollection<BlobUploadRequest> blobs,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(blobs);

        return await BlobStorageHelpers
            .RunBulkAsync(
                container,
                blobs,
                _options.MaxBulkParallelism,
                static blob => blob.Path,
                async (location, blob, ct) =>
                {
                    await UploadAsync(location, blob.Stream, blob.ContentType, blob.Metadata, ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Delete

    public async ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (blobsHash, infoHash, key) = _Resolve(location);

        return await _DeleteResolvedAsync(blobsHash, infoHash, key, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> _DeleteResolvedAsync(
        string blobsHash,
        string infoHash,
        string key,
        CancellationToken cancellationToken
    )
    {
        _logger.LogDeletingPath(key);

        // Atomic delete via Lua so both content and info are removed together.
        var result = await _unsentOnlyRetryPipeline
            .ExecuteAsync(
                async _ =>
                    await Database
                        .ScriptEvaluateAsync(_DeleteScript, [blobsHash, infoHash], [key])
                        .ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        return (int)result == 1;
    }

    private async Task<bool[]> _BatchDeleteResolvedAsync(
        string blobsHash,
        string infoHash,
        string[] keys,
        CancellationToken cancellationToken
    )
    {
        var argv = new RedisValue[keys.Length];

        for (var i = 0; i < keys.Length; i++)
        {
            argv[i] = keys[i];
        }

        var result = await _unsentOnlyRetryPipeline
            .ExecuteAsync(
                async _ =>
                    await Database
                        .ScriptEvaluateAsync(_BatchDeleteScript, [blobsHash, infoHash], argv)
                        .ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        var raw = (RedisResult[]?)result;
        var outcomes = new bool[keys.Length];

        if (raw is null)
        {
            return outcomes;
        }

        var len = Math.Min(raw.Length, keys.Length);

        for (var i = 0; i < len; i++)
        {
            outcomes[i] = (int)raw[i] == 1;
        }

        return outcomes;
    }

    #endregion

    #region Bulk Delete

    public async ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
        string container,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(container);
        Argument.IsNotNull(paths);
        cancellationToken.ThrowIfCancellationRequested();

        if (paths.Count == 0)
        {
            return [];
        }

        var items = paths.AsIReadOnlyList();
        var results = new BlobBulkResult[items.Count];

        // First pass: validate and resolve every path through the single seam so an unaddressable key fails only its
        // own entry while addressable keys are batched into chunked Lua HDEL round-trips (all share one hash slot).
        var batchEntries = new List<(int Index, BlobLocation Location, string Key)>(items.Count);
        string? blobsHash = null;
        string? infoHash = null;

        for (var i = 0; i < items.Count; i++)
        {
            try
            {
                var location = new BlobLocation(container, items[i]);
                var (resolvedBlobsHash, resolvedInfoHash, key) = _Resolve(location);
                blobsHash ??= resolvedBlobsHash;
                infoHash ??= resolvedInfoHash;
                batchEntries.Add((i, location, key));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                results[i] = BlobBulkResult.Failed(container, items[i], e);
            }
        }

        if (batchEntries.Count > 0)
        {
            foreach (var chunk in batchEntries.Chunk(_DeleteBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var keys = new string[chunk.Length];

                for (var j = 0; j < chunk.Length; j++)
                {
                    keys[j] = chunk[j].Key;
                }

                try
                {
                    var outcomes = await _BatchDeleteResolvedAsync(blobsHash!, infoHash!, keys, cancellationToken)
                        .ConfigureAwait(false);

                    for (var j = 0; j < chunk.Length; j++)
                    {
                        results[chunk[j].Index] = outcomes[j]
                            ? BlobBulkResult.Succeeded(chunk[j].Location)
                            : BlobBulkResult.NotFound(chunk[j].Location);
                    }
                }
                catch (OperationCanceledException oce)
                    when (oce.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    for (var j = 0; j < chunk.Length; j++)
                    {
                        results[chunk[j].Index] = BlobBulkResult.Failed(chunk[j].Location, e);
                    }
                }
            }
        }

        return results;
    }

    public async ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        var (blobsHash, infoHash, prefix) = _ResolveQuery(query);
        var match = _ToRedisGlobPrefixMatch(prefix);

        // Walk the HSCAN cursor to completion to collect every field under the prefix, then delete in chunks. The
        // cursor is exhausted when it returns to "0"; COUNT is only a hint, so each batch is approximate.
        var keys = new List<string>();
        var cursor = "0";

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (nextCursor, entries) = await _HashScanAsync(infoHash, match, cursor, _ScanBatchSize, cancellationToken)
                .ConfigureAwait(false);

            if (entries is not null)
            {
                for (var i = 0; i + 1 < entries.Length; i += 2)
                {
                    var field = (string?)entries[i];

                    if (field is not null)
                    {
                        keys.Add(field);
                    }
                }
            }

            cursor = nextCursor;
        } while (!string.Equals(cursor, "0", StringComparison.Ordinal));

        // HSCAN may surface the same field twice across a rehash; de-dup so the work and the returned count are clean.
        var distinctKeys = keys.Distinct(StringComparer.Ordinal).ToList();

        _logger.LogDeletingFiles(distinctKeys.Count, prefix);

        // Delete each resolved field directly in batched Lua chunks (bypassing BlobLocation re-validation): the fields
        // come from scanning this container's own info hash, so they are valid backend keys even when their shape
        // (e.g. an out-of-band reserved suffix) would be rejected by new BlobLocation.
        var count = 0;
        List<Exception>? failures = null;

        foreach (var chunk in distinctKeys.Chunk(_DeleteBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var outcomes = await _BatchDeleteResolvedAsync(blobsHash, infoHash, chunk, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var deleted in outcomes)
                {
                    if (deleted)
                    {
                        count++;
                    }
                }
            }
            catch (OperationCanceledException oce)
                when (oce.CancellationToken == cancellationToken || cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                (failures ??= []).Add(e);
            }
        }

        if (failures is { Count: > 0 })
        {
            throw new AggregateException(
                $"DeleteAllAsync({infoHash}, {prefix}) failed for {failures.Count} batch(es).",
                failures
            );
        }

        _logger.LogFinishedDeletingFiles(count, prefix);

        return count;
    }

    #endregion

    #region Move / Copy

    public async ValueTask<bool> MoveAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (srcBlobsHash, srcInfoHash, srcKey) = _Resolve(source);
        var (dstBlobsHash, dstInfoHash, dstKey) = _Resolve(destination);

        if (
            string.Equals(srcBlobsHash, dstBlobsHash, StringComparison.Ordinal)
            && string.Equals(srcKey, dstKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-move is a no-op: the Lua HSET-then-HDEL on the same field would delete the blob.
            return true;
        }

        _logger.LogMovingPath(srcKey, dstKey);

        try
        {
            if (!_SameSlot(srcBlobsHash, dstBlobsHash))
            {
                return await _MoveAcrossSlotsAsync(
                        (srcBlobsHash, srcInfoHash, srcKey),
                        (dstBlobsHash, dstInfoHash, dstKey),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Within one slot, Redis performs the copy-then-delete atomically inside one Lua script, which is strictly
            // stronger than the contract's "non-atomic, best-effort rollback" promise. The script rejects an occupied
            // destination (never overwrites): it returns 1 on success, 0 when the source is missing, -1 when the
            // destination is occupied — both 0 and -1 surface as false.
            var result = await _unsentOnlyRetryPipeline
                .ExecuteAsync(
                    async _ =>
                        await Database
                            .ScriptEvaluateAsync(
                                _MoveScript,
                                [srcBlobsHash, srcInfoHash, dstBlobsHash, dstInfoHash],
                                [srcKey, dstKey]
                            )
                            .ConfigureAwait(false),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return (int)result == 1;
        }
        catch (Exception e)
        {
            _logger.LogErrorMovingPath(e, srcKey, dstKey, e.Message);

            throw;
        }
    }

    public async ValueTask<bool> CopyAsync(
        BlobLocation source,
        BlobLocation destination,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (srcBlobsHash, srcInfoHash, srcKey) = _Resolve(source);
        var (dstBlobsHash, dstInfoHash, dstKey) = _Resolve(destination);

        if (
            string.Equals(srcBlobsHash, dstBlobsHash, StringComparison.Ordinal)
            && string.Equals(srcKey, dstKey, StringComparison.Ordinal)
        )
        {
            // A resolved self-copy is a no-op; copying a blob onto itself has nothing to do.
            return true;
        }

        _logger.LogCopyingPath(srcKey, dstKey);

        try
        {
            if (!_SameSlot(srcBlobsHash, dstBlobsHash))
            {
                return await _CopyAcrossSlotsAsync(
                        (srcBlobsHash, srcInfoHash, srcKey),
                        (dstBlobsHash, dstInfoHash, dstKey),
                        refuseOccupied: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            var result = await _retryPipeline
                .ExecuteAsync(
                    async _ =>
                        await Database
                            .ScriptEvaluateAsync(
                                _CopyScript,
                                [srcBlobsHash, srcInfoHash, dstBlobsHash, dstInfoHash],
                                [srcKey, dstKey]
                            )
                            .ConfigureAwait(false),
                    cancellationToken
                )
                .ConfigureAwait(false);

            return (int)result == 1;
        }
        catch (Exception e)
        {
            _logger.LogErrorCopyingPath(e, srcKey, dstKey, e.Message);

            throw;
        }
    }

    // Both hashes of one container share a hash tag, so comparing the content hashes compares the containers' slots.
    // On a standalone server every key reports the same (absent) slot, so the atomic single-script path always runs.
    private bool _SameSlot(string srcBlobsHash, string dstBlobsHash)
    {
        return string.Equals(srcBlobsHash, dstBlobsHash, StringComparison.Ordinal)
            || _options.ConnectionMultiplexer.HashSlot(srcBlobsHash)
                == _options.ConnectionMultiplexer.HashSlot(dstBlobsHash);
    }

    private async Task<bool> _MoveAcrossSlotsAsync(
        (string BlobsHash, string InfoHash, string Key) source,
        (string BlobsHash, string InfoHash, string Key) destination,
        CancellationToken cancellationToken
    )
    {
        return await BlobStorageHelpers
            .MoveViaCopyThenDeleteAsync(
                destinationExistsAsync: ct => _HashExistsAsync(destination.BlobsHash, destination.Key, ct),
                // The write refuses an occupied destination itself, so a writer that lands between the existence
                // check and the copy is never overwritten.
                copyAsync: async ct =>
                    await _CopyAcrossSlotsAsync(source, destination, refuseOccupied: true, ct).ConfigureAwait(false),
                deleteSourceAsync: async ct =>
                    await _DeleteResolvedAsync(source.BlobsHash, source.InfoHash, source.Key, ct).ConfigureAwait(false),
                sourceExistsAsync: ct => _HashExistsAsync(source.BlobsHash, source.Key, ct),
                // MoveAsync logs the delete failure when the helper rethrows it, so the rollback logs only its own.
                rollbackDestinationAsync: async _ =>
                {
                    try
                    {
                        await _DeleteResolvedAsync(
                                destination.BlobsHash,
                                destination.InfoHash,
                                destination.Key,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                    }
                    catch (Exception rollbackException)
                    {
                        _logger.LogFailedToRollbackDestination(rollbackException, destination.Key);
                    }
                },
                logDestinationKeptSourceGone: e => _logger.LogMoveKeptDestinationSourceGone(e, source.Key),
                logSourceCheckFailed: e => _logger.LogMoveSourceCheckFailed(e, source.Key),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<bool> _CopyAcrossSlotsAsync(
        (string BlobsHash, string InfoHash, string Key) source,
        (string BlobsHash, string InfoHash, string Key) destination,
        bool refuseOccupied,
        CancellationToken cancellationToken
    )
    {
        var read = await _retryPipeline
            .ExecuteAsync(
                async _ =>
                    await Database
                        .ScriptEvaluateAsync(_ReadScript, [source.BlobsHash, source.InfoHash], [source.Key])
                        .ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (read.IsNull)
        {
            return false;
        }

        var parts = (RedisResult[])read!;
        var blobData = (byte[])parts[0]!;
        var infoData = parts[1].IsNull ? [] : (byte[])parts[1]!;

        // An overwriting write is safe to re-run; one that refuses an occupied destination would refuse its own write.
        var pipeline = refuseOccupied ? _unsentOnlyRetryPipeline : _retryPipeline;
        var result = await pipeline
            .ExecuteAsync(
                async _ =>
                    await Database
                        .ScriptEvaluateAsync(
                            _WriteScript,
                            [destination.BlobsHash, destination.InfoHash],
                            [destination.Key, blobData, infoData, refuseOccupied ? "1" : "0"]
                        )
                        .ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        return (int)result == 1;
    }

    private async ValueTask<bool> _HashExistsAsync(string hash, string key, CancellationToken cancellationToken)
    {
        return await _retryPipeline
            .ExecuteAsync(async _ => await Database.HashExistsAsync(hash, key).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
    }

    #endregion

    #region Exists

    public async ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default)
    {
        var (_, infoHash, key) = _Resolve(location);

        _logger.LogCheckingIfPathExists(key);

        return await _retryPipeline
            .ExecuteAsync(
                async _ => await Database.HashExistsAsync(infoHash, key).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Download / Info

    public async ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (blobsHash, infoHash, key) = _Resolve(location);

        _logger.LogGettingFileStream(key);

        // Read blob bytes and stored BlobInfo in one atomic Lua snapshot so a concurrent overwrite or delete
        // cannot pair one version's bytes with another version's (or missing) metadata.
        var read = await _retryPipeline
            .ExecuteAsync(
                async _ =>
                    await Database.ScriptEvaluateAsync(_ReadScript, [blobsHash, infoHash], [key]).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (read.IsNull)
        {
            _logger.LogFileNotFound(key);

            return null;
        }

        var parts = (RedisResult[])read!;
        var fileContent = (byte[])parts[0]!;
        var blobInfo = parts[1].IsNull ? null : _serializer.Deserialize<BlobInfo>((byte[])parts[1]!);

        var stream = new MemoryStream(fileContent);

        return new BlobDownloadResult(
            stream,
            location.Path,
            BlobStorageHelpers.ToUserMetadata(blobInfo?.Metadata),
            stream.Length
        );
    }

    public async ValueTask<BlobInfo?> GetBlobInfoAsync(
        BlobLocation location,
        CancellationToken cancellationToken = default
    )
    {
        var (_, infoHash, key) = _Resolve(location);

        _logger.LogGettingFileInfo(key);

        var blobInfo = await _GetBlobInfoResolvedAsync(infoHash, key, cancellationToken).ConfigureAwait(false);

        if (blobInfo is null)
        {
            _logger.LogFileNotFound(key);

            return null;
        }

        // Normalize BlobKey to the resolved field so identity is stable even if a stored key is stale after a move.
        return new BlobInfo
        {
            BlobKey = key,
            Created = blobInfo.Created,
            Modified = blobInfo.Modified,
            Size = blobInfo.Size,
            Metadata = BlobStorageHelpers.ToUserMetadata(blobInfo.Metadata),
        };
    }

    private async Task<BlobInfo?> _GetBlobInfoResolvedAsync(
        string infoHash,
        string key,
        CancellationToken cancellationToken
    )
    {
        var blobInfo = await _retryPipeline
            .ExecuteAsync(
                static async (state, _) =>
                    await state.Database.HashGetAsync(state.infoHash, state.key).ConfigureAwait(false),
                (Database, infoHash, key),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!blobInfo.HasValue)
        {
            return null;
        }

        return _serializer.Deserialize<BlobInfo>((byte[])blobInfo!);
    }

    #endregion

    #region List

    public async ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(query);

        var (_, infoHash, prefix) = _ResolveQuery(query);
        var match = _ToRedisGlobPrefixMatch(prefix);

        // Unwrap the shared opaque envelope before handing the cursor to HSCAN, so a malformed/forged caller token
        // fails as a clean ArgumentException instead of surfacing a raw Redis server error.
        var decodedCursor = BlobStorageHelpers.DecodeContinuationToken(query.ContinuationToken);

        // HSCAN cursors are unsigned integers, so a decoded-but-non-numeric token is provably foreign here; reject it
        // with the same ArgumentException shape as a malformed envelope rather than letting the server error out.
        if (
            decodedCursor is not null
            && !ulong.TryParse(decodedCursor, NumberStyles.None, CultureInfo.InvariantCulture, out _)
        )
        {
            throw new ArgumentException(
                "The continuation token is not a valid opaque token produced by this provider.",
                nameof(query)
            );
        }

        var cursor = decodedCursor ?? "0";

        // HSCAN is a cursor-based scan, NOT an ordered range query: it returns fields in an unspecified,
        // non-lexicographic order and MAY yield the same field more than once if the hash is rehashed mid-scan.
        // The opaque cursor round-trips as the page's ContinuationToken (a "0" cursor marks the end). COUNT is only a
        // hint, so the page size is approximate; we return exactly one server batch and never cap it, because capping
        // would silently drop fields the cursor has already advanced past. This is the weaker emulated tier compared
        // to backends with native paging support.
        var (nextCursor, entries) = await _HashScanAsync(infoHash, match, cursor, query.PageSize, cancellationToken)
            .ConfigureAwait(false);

        var items = _ParseBlobInfos(entries, query.IncludeMetadata);

        var continuationToken = string.Equals(nextCursor, "0", StringComparison.Ordinal)
            ? null
            : BlobStorageHelpers.EncodeContinuationToken(nextCursor);

        return new BlobPage(items, continuationToken);
    }

    private async Task<(string NextCursor, RedisResult[]? Entries)> _HashScanAsync(
        string infoHash,
        string match,
        string cursor,
        int count,
        CancellationToken cancellationToken
    )
    {
        var raw = await _retryPipeline
            .ExecuteAsync(
                async _ =>
                    await Database
                        .ScriptEvaluateAsync(_HashScanScript, [infoHash], [cursor, match, count])
                        .ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        var top = (RedisResult[]?)raw;

        if (top is null || top.Length < 2)
        {
            return ("0", null);
        }

        // HSCAN replies are a two-element array: [next-cursor, [field1, value1, field2, value2, ...]].
        var nextCursor = (string?)top[0] ?? "0";
        var entries = (RedisResult[]?)top[1];

        return (nextCursor, entries);
    }

    private static string _ToRedisGlobPrefixMatch(string? prefix)
    {
        return string.IsNullOrEmpty(prefix) ? "*" : _EscapeRedisGlob(prefix) + "*";
    }

    private static string _EscapeRedisGlob(string value)
    {
        var builder = new StringBuilder(value.Length);

        foreach (var ch in value)
        {
            if (ch is '*' or '?' or '[' or ']' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private List<BlobInfo> _ParseBlobInfos(RedisResult[]? entries, bool includeMetadata)
    {
        if (entries is null || entries.Length == 0)
        {
            return [];
        }

        var items = new List<BlobInfo>(entries.Length / 2);

        for (var i = 0; i + 1 < entries.Length; i += 2)
        {
            var field = (string?)entries[i];
            var value = (byte[]?)entries[i + 1];

            if (field is null || value is null)
            {
                continue;
            }

            var info = _serializer.Deserialize<BlobInfo>(value);

            if (info is null)
            {
                continue;
            }

            // The hash field name is the source of truth for the key (a stored BlobKey can be stale after a move).
            // List omits per-object metadata by default; surface it only when the caller opts in via
            // BlobQuery.IncludeMetadata so listings are uniform with the other providers.
            items.Add(
                new BlobInfo
                {
                    BlobKey = field,
                    Created = info.Created,
                    Modified = info.Modified,
                    Size = info.Size,
                    Metadata = includeMetadata ? BlobStorageHelpers.ToUserMetadata(info.Metadata) : null,
                }
            );
        }

        return items;
    }

    #endregion

    #region Resolve

    private (string BlobsHash, string InfoHash, string Key) _Resolve(BlobLocation location)
    {
        var (container, key) = BlobLocationResolver.Resolve(location, _normalizer);
        var (blobsHash, infoHash) = RedisBlobKeys.Build(container);

        return (blobsHash, infoHash, key);
    }

    private (string BlobsHash, string InfoHash, string? Prefix) _ResolveQuery(BlobQuery query)
    {
        var (container, prefix) = BlobLocationResolver.ResolveQuery(query, _normalizer);
        var (blobsHash, infoHash) = RedisBlobKeys.Build(container);

        return (blobsHash, infoHash, prefix);
    }

    #endregion

    #region Size Validation

    private async Task _CopyWithSizeLimitAsync(Stream source, MemoryStream destination, CancellationToken ct)
    {
        if (_options.MaxBlobSizeBytes <= 0)
        {
            await source.CopyToAsync(destination, 0x14000, ct).ConfigureAwait(false);

            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(0x14000);

        try
        {
            long totalBytes = 0;
            int bytesRead;

            while ((bytesRead = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                totalBytes += bytesRead;

                if (totalBytes > _options.MaxBlobSizeBytes)
                {
                    throw new ArgumentException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Blob exceeds maximum size of {_options.MaxBlobSizeBytes} bytes. Redis blob storage is intended for small/ephemeral blobs only."
                        ),
                        nameof(source)
                    );
                }

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Blob content is user data; do not leak it into the shared pool.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    #endregion

    #region Dispose

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    #endregion
}

internal static partial class RedisBlobStorageLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "StreamPositionReset",
        Level = LogLevel.Warning,
        Message = "Stream position was {Position}, resetting to 0 for blob {BlobKey}"
    )]
    internal static partial void LogStreamPositionReset(this ILogger logger, long position, string blobKey);

    [LoggerMessage(
        EventId = 2,
        EventName = "ErrorSavingBlob",
        Level = LogLevel.Error,
        Message = "Error saving {Path}: {Message}"
    )]
    internal static partial void LogErrorSavingBlob(
        this ILogger logger,
        Exception exception,
        string path,
        string message
    );

    [LoggerMessage(EventId = 3, EventName = "DeletingPath", Level = LogLevel.Trace, Message = "Deleting {Path}")]
    internal static partial void LogDeletingPath(this ILogger logger, string path);

    [LoggerMessage(
        EventId = 4,
        EventName = "DeletingFiles",
        Level = LogLevel.Information,
        Message = "Deleting {FileCount} files under prefix {Prefix}"
    )]
    internal static partial void LogDeletingFiles(this ILogger logger, int fileCount, string? prefix);

    [LoggerMessage(
        EventId = 5,
        EventName = "FinishedDeletingFiles",
        Level = LogLevel.Trace,
        Message = "Finished deleting {FileCount} files under prefix {Prefix}"
    )]
    internal static partial void LogFinishedDeletingFiles(this ILogger logger, int fileCount, string? prefix);

    [LoggerMessage(
        EventId = 6,
        EventName = "MovingPath",
        Level = LogLevel.Information,
        Message = "Moving {Path} to {NewPath}"
    )]
    internal static partial void LogMovingPath(this ILogger logger, string path, string newPath);

    [LoggerMessage(
        EventId = 7,
        EventName = "ErrorMovingPath",
        Level = LogLevel.Error,
        Message = "Error moving {Path} to {NewPath}: {Message}"
    )]
    internal static partial void LogErrorMovingPath(
        this ILogger logger,
        Exception exception,
        string path,
        string newPath,
        string message
    );

    [LoggerMessage(
        EventId = 8,
        EventName = "CopyingPath",
        Level = LogLevel.Trace,
        Message = "Copying {Path} to {TargetPath}"
    )]
    internal static partial void LogCopyingPath(this ILogger logger, string path, string targetPath);

    [LoggerMessage(
        EventId = 9,
        EventName = "ErrorCopyingPath",
        Level = LogLevel.Error,
        Message = "Error copying {Path} to {TargetPath}: {Message}"
    )]
    internal static partial void LogErrorCopyingPath(
        this ILogger logger,
        Exception exception,
        string path,
        string targetPath,
        string message
    );

    [LoggerMessage(
        EventId = 10,
        EventName = "CheckingIfPathExists",
        Level = LogLevel.Trace,
        Message = "Checking if {Path} exists"
    )]
    internal static partial void LogCheckingIfPathExists(this ILogger logger, string path);

    [LoggerMessage(
        EventId = 11,
        EventName = "GettingFileStream",
        Level = LogLevel.Trace,
        Message = "Getting file stream for {Path}"
    )]
    internal static partial void LogGettingFileStream(this ILogger logger, string path);

    [LoggerMessage(
        EventId = 12,
        EventName = "FileNotFound",
        Level = LogLevel.Debug,
        Message = "File not found: {Path}"
    )]
    internal static partial void LogFileNotFound(this ILogger logger, string path);

    [LoggerMessage(
        EventId = 13,
        EventName = "GettingFileInfo",
        Level = LogLevel.Trace,
        Message = "Getting file info for {Path}"
    )]
    internal static partial void LogGettingFileInfo(this ILogger logger, string path);

    [LoggerMessage(
        EventId = 14,
        EventName = "RedisRetry",
        Level = LogLevel.Warning,
        Message = "Retrying Redis operation (attempt {Attempt}) after {Delay:g}"
    )]
    internal static partial void LogRedisRetry(this ILogger logger, int attempt, TimeSpan delay, Exception? exception);

    [LoggerMessage(
        EventId = 15,
        EventName = "FailedToRollbackDestination",
        Level = LogLevel.Error,
        Message = "Failed to roll back the copy at {Path} after a failed move; the blob now exists at both locations"
    )]
    internal static partial void LogFailedToRollbackDestination(this ILogger logger, Exception exception, string path);

    [LoggerMessage(
        EventId = 16,
        EventName = "MoveKeptDestinationSourceGone",
        Level = LogLevel.Warning,
        Message = "Deleting the move source {Path} failed after it was already removed; the destination copy is kept"
    )]
    internal static partial void LogMoveKeptDestinationSourceGone(
        this ILogger logger,
        Exception exception,
        string path
    );

    [LoggerMessage(
        EventId = 17,
        EventName = "MoveSourceCheckFailed",
        Level = LogLevel.Error,
        Message = "Could not check the move source {Path} after its delete failed; the destination copy is kept"
    )]
    internal static partial void LogMoveSourceCheckFailed(this ILogger logger, Exception exception, string path);
}
