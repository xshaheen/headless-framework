// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Pipelines;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Models;
using Microsoft.Extensions.Time.Testing;
using tusdotnet.Models;

namespace Tests.Azure;

public sealed class TusAzureStoreBehaviorTests : TestBase
{
    private const string _ContainerName = "tus-uploads";
    private const string _BlobPrefix = "uploads/";

    [Fact]
    public async Task should_discard_unverified_checksum_trailer_chunk_when_set_upload_length_finalizes_at_verified_length()
    {
        // given - a deferred-length upload with 50 verified bytes and a 50-byte unverified trailing block
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var metadata = TusAzureMetadata.FromTus(null);
        metadata.UploadLength = null;
        metadata.LastChunkOffset = 50;
        metadata.VerifiedOffset = 50;

        var currentEtag = new ETag("\"etag-1\"");
        var currentMetadata = metadata.ToAzure();
        var currentContentLength = 100L;
        List<string>? committedBlockIds = null;

        var blobClient = _CreateBlobClient(blobName);
        var blockBlobClient = _CreateBlockBlobClient(blobName);

        blobClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobProperties(
                            eTag: currentEtag,
                            contentLength: currentContentLength,
                            metadata: new Dictionary<string, string>(currentMetadata, StringComparer.Ordinal)
                        ),
                        Substitute.For<Response>()
                    )
                )
            );

        blockBlobClient
            .GetBlockListAsync(
                BlockListTypes.Committed,
                Arg.Any<string?>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlockList(
                            [
                                BlobsModelFactory.BlobBlock("YmxvY2stMQ==", 50),
                                BlobsModelFactory.BlobBlock("YmxvY2stMg==", 50),
                            ],
                            []
                        ),
                        Substitute.For<Response>()
                    )
                )
            );

        blockBlobClient
            .CommitBlockListAsync(
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<CommitBlockListOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                committedBlockIds = [.. callInfo.Arg<IEnumerable<string>>()];
                var opts = callInfo.Arg<CommitBlockListOptions>();
                currentMetadata = new Dictionary<string, string>(opts.Metadata, StringComparer.Ordinal);
                currentContentLength = committedBlockIds.Count == 1 ? 50L : 100L;
                currentEtag = new ETag("\"etag-2\"");
                return Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobContentInfo(
                            currentEtag,
                            DateTimeOffset.UnixEpoch,
                            null,
                            null,
                            null,
                            null,
                            0
                        ),
                        Substitute.For<Response>()
                    )
                );
            });

        blobClient
            .SetMetadataAsync(
                Arg.Any<IDictionary<string, string>>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                currentMetadata = new Dictionary<string, string>(
                    callInfo.Arg<IDictionary<string, string>>(),
                    StringComparer.Ordinal
                );
                currentEtag = new ETag("\"etag-3\"");
                return Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobInfo(currentEtag, DateTimeOffset.UnixEpoch),
                        Substitute.For<Response>()
                    )
                );
            });

        var store = _CreateStore(
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            blobClient,
            blockBlobClient
        );

        // when
        await store.SetUploadLengthAsync(fileId, 50, AbortToken);

        // then - unverified trailing block was rolled back before finalizing UploadLength
        committedBlockIds.Should().Equal("YmxvY2stMQ==");
        currentContentLength.Should().Be(50);
        currentMetadata[TusAzureMetadata.UploadLengthKey].Should().Be("50");
        currentMetadata.Should().NotContainKey(TusAzureMetadata.VerifiedOffsetKey);
    }

    [Fact]
    public async Task should_copy_only_verified_blocks_in_create_final_file_when_partial_has_unverified_tail()
    {
        // given - a partial blob whose committed blocks include 50 unverified bytes beyond VerifiedLength = 50
        var partialId = Guid.NewGuid().ToString("N");
        var partialBlobName = _BlobPrefix + partialId;
        var partialMeta = TusAzureMetadata.FromTus(null);
        partialMeta.UploadLength = 50;
        partialMeta.ConcatType = "partial";
        partialMeta.VerifiedOffset = 50;
        partialMeta.LastChunkOffset = 50;

        var partialBlobClient = _CreateBlobClient(partialBlobName);
        var partialBlockBlobClient = _CreateBlockBlobClient(partialBlobName);
        var finalBlockBlobClient = _CreateBlockBlobClient(_BlobPrefix + "final");

        partialBlobClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobProperties(
                            eTag: new ETag("\"etag-p\""),
                            contentLength: 100,
                            metadata: partialMeta.ToAzure()
                        ),
                        Substitute.For<Response>()
                    )
                )
            );

        partialBlockBlobClient
            .GetBlockListAsync(
                BlockListTypes.Committed,
                Arg.Any<string?>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlockList(
                            [
                                BlobsModelFactory.BlobBlock("YmxvY2stMQ==", 50),
                                BlobsModelFactory.BlobBlock("YmxvY2stMg==", 50),
                            ],
                            []
                        ),
                        Substitute.For<Response>()
                    )
                )
            );

        List<HttpRange> copiedRanges = [];
        finalBlockBlobClient
            .StageBlockFromUriAsync(
                Arg.Any<Uri>(),
                Arg.Any<string>(),
                Arg.Any<StageBlockFromUriOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                copiedRanges.Add(callInfo.Arg<StageBlockFromUriOptions>().SourceRange);
                return Task.FromResult(
                    Response.FromValue(BlobsModelFactory.BlockInfo([], null, null, null), Substitute.For<Response>())
                );
            });

        IDictionary<string, string>? finalMetadata = null;
        finalBlockBlobClient
            .CommitBlockListAsync(
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<CommitBlockListOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                finalMetadata = callInfo.Arg<CommitBlockListOptions>().Metadata;
                return Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobContentInfo(
                            new ETag("\"etag-f\""),
                            DateTimeOffset.UnixEpoch,
                            null,
                            null,
                            null,
                            null,
                            0
                        ),
                        Substitute.For<Response>()
                    )
                );
            });

        var containerClient = new RoutingBlobContainerClient(
            name =>
                string.Equals(name, partialBlobName, StringComparison.Ordinal)
                    ? partialBlobClient
                    : _CreateBlobClient(name),
            name =>
                string.Equals(name, partialBlobName, StringComparison.Ordinal)
                    ? partialBlockBlobClient
                    : finalBlockBlobClient
        );

        var serviceClient = Substitute.For<BlobServiceClient>();
        serviceClient.GetBlobContainerClient(_ContainerName).Returns(containerClient);

        var store = new TusAzureStore(
            serviceClient,
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix }
        );

        // when
        _ = await store.CreateFinalFileAsync([partialId], metadata: null, AbortToken);

        // then - only the 50 verified bytes were copied, and final UploadLength is 50
        copiedRanges.Should().Equal(new HttpRange(0, 50));
        finalMetadata![TusAzureMetadata.UploadLengthKey].Should().Be("50");
    }

    [Fact]
    public async Task should_not_count_already_deleted_blob_in_removed_expired_uploads_count()
    {
        // given - an expired upload that was concurrently deleted before DeleteIfExistsAsync ran
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;

        var itemMeta = TusAzureMetadata.FromTus(null);
        itemMeta.UploadLength = 100;
        itemMeta.ExpiresAt = now.AddMinutes(-5);
        var blobItem = BlobsModelFactory.BlobItem(
            name: blobName,
            properties: BlobsModelFactory.BlobItemProperties(
                accessTierInferred: false,
                contentLength: 10,
                eTag: new ETag("\"etag-1\"")
            ),
            metadata: itemMeta.ToAzure()
        );

        var blobClient = _CreateBlobClient(blobName);
        blobClient
            .DeleteIfExistsAsync(
                DeleteSnapshotsOption.IncludeSnapshots,
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Response.FromValue(false, Substitute.For<Response>())));

        var containerClient = Substitute.For<BlobContainerClient>();
        containerClient
            .GetBlobsAsync(
                Arg.Any<BlobTraits>(),
                Arg.Any<BlobStates>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                AsyncPageable<BlobItem>.FromPages([
                    Page<BlobItem>.FromValues([blobItem], null, Substitute.For<Response>()),
                ])
            );
        containerClient.GetBlobClient(blobName).Returns(blobClient);

        var serviceClient = Substitute.For<BlobServiceClient>();
        serviceClient.GetBlobContainerClient(_ContainerName).Returns(containerClient);

        var store = new TusAzureStore(
            serviceClient,
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            timeProvider: timeProvider
        );

        // when
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then
        removed.Should().Be(0);
    }

    [Fact]
    public async Task should_ignore_404_when_blob_is_deleted_concurrently_during_set_expiration()
    {
        // given - GetPropertiesAsync sees the blob, then a concurrent delete makes SetMetadataAsync return 404
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var blobClient = _CreateBlobClient(blobName);

        var expMeta = TusAzureMetadata.FromTus(null);
        expMeta.UploadLength = 100;
        blobClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobProperties(
                            eTag: new ETag("\"etag-1\""),
                            contentLength: 10,
                            metadata: expMeta.ToAzure()
                        ),
                        Substitute.For<Response>()
                    )
                ),
                Task.FromException<Response<BlobProperties>>(new RequestFailedException(404, "BlobNotFound"))
            );

        blobClient
            .SetMetadataAsync(
                Arg.Any<IDictionary<string, string>>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<Response<BlobInfo>>(new RequestFailedException(404, "BlobNotFound")));

        var store = _CreateStore(
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            blobClient,
            _CreateBlockBlobClient(blobName)
        );

        // when
        var act = async () =>
            await store.SetExpirationAsync(fileId, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_clamp_no_split_pipeline_buffer_to_max_no_split_buffer_size()
    {
        // given - no-split mode with a tiny MaxNoSplitBufferSize and a large BlobDefaultChunkSize
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var blobClient = _CreateBlobClient(blobName);
        var blockBlobClient = _CreateBlockBlobClient(blobName);

        _SetupEmptyUpload(blobClient, blockBlobClient, uploadLength: null);

        var store = _CreateStore(
            new TusAzureStoreOptions
            {
                ContainerName = _ContainerName,
                BlobPrefix = _BlobPrefix,
                EnableChunkSplitting = false,
                BlobDefaultChunkSize = 16 * 1024 * 1024,
                BlobMaxChunkSize = 16 * 1024 * 1024,
                MaxNoSplitBufferSize = 4_096,
            },
            blobClient,
            blockBlobClient
        );

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[128], AbortToken);
        await pipe.Writer.CompleteAsync();

        // when
        var before = GC.GetAllocatedBytesForCurrentThread();
        var written = await store.AppendDataAsync(fileId, pipe.Reader, AbortToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // then - rented buffer stays bounded by MaxNoSplitBufferSize rather than renting 16 MiB
        written.Should().Be(128);
        allocated.Should().BeGreaterThanOrEqualTo(0);
        allocated.Should().BeLessThan(1 * 1024 * 1024);
    }

    [Fact]
    public async Task should_not_stage_empty_block_for_zero_byte_seekable_stream_when_chunk_splitting_is_disabled()
    {
        // given
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var blobClient = _CreateBlobClient(blobName);
        var blockBlobClient = _CreateBlockBlobClient(blobName);

        _SetupEmptyUpload(blobClient, blockBlobClient, uploadLength: 100);

        var store = _CreateStore(
            new TusAzureStoreOptions
            {
                ContainerName = _ContainerName,
                BlobPrefix = _BlobPrefix,
                EnableChunkSplitting = false,
            },
            blobClient,
            blockBlobClient
        );

        // when
        await using var empty = new MemoryStream([]);
        var written = await store.AppendDataAsync(fileId, empty, AbortToken);

        // then - 0 bytes reported, StageBlockAsync is never invoked with an empty body
        written.Should().Be(0);
        blockBlobClient
            .ReceivedCalls()
            .Select(c => c.GetMethodInfo().Name)
            .Should()
            .NotContain(nameof(BlockBlobClient.StageBlockAsync));
    }

    [Fact]
    public async Task should_handle_huge_upload_length_without_overflow_in_split_stream_append()
    {
        // given - Upload-Length = long.MaxValue with default 16 MiB BlobMaxChunkSize
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var blobClient = _CreateBlobClient(blobName);
        var blockBlobClient = _CreateBlockBlobClient(blobName);

        _SetupEmptyUpload(blobClient, blockBlobClient, uploadLength: long.MaxValue);

        var store = _CreateStore(
            new TusAzureStoreOptions
            {
                ContainerName = _ContainerName,
                BlobPrefix = _BlobPrefix,
                EnableChunkSplitting = true,
            },
            blobClient,
            blockBlobClient
        );

        // when
        await using var body = new MemoryStream([42]);
        var written = await store.AppendDataAsync(fileId, body, AbortToken);

        // then
        written.Should().Be(1);
    }

    [Fact]
    public async Task should_propagate_cancellation_from_before_remove_and_stop_removing_remaining_uploads()
    {
        // given - two expired blobs; callback cancels and throws OperationCanceledException on the first
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var id1 = Guid.NewGuid().ToString("N");
        var id2 = Guid.NewGuid().ToString("N");

        var meta1 = TusAzureMetadata.FromTus(null);
        meta1.UploadLength = 100;
        meta1.ExpiresAt = now.AddMinutes(-5);
        var item1 = BlobsModelFactory.BlobItem(
            name: _BlobPrefix + id1,
            properties: BlobsModelFactory.BlobItemProperties(false, contentLength: 10, eTag: new ETag("\"e1\"")),
            metadata: meta1.ToAzure()
        );
        var meta2 = TusAzureMetadata.FromTus(null);
        meta2.UploadLength = 100;
        meta2.ExpiresAt = now.AddMinutes(-5);
        var item2 = BlobsModelFactory.BlobItem(
            name: _BlobPrefix + id2,
            properties: BlobsModelFactory.BlobItemProperties(false, contentLength: 10, eTag: new ETag("\"e2\"")),
            metadata: meta2.ToAzure()
        );

        var client1 = _CreateBlobClient(_BlobPrefix + id1);
        var client2 = _CreateBlobClient(_BlobPrefix + id2);

        var containerClient = Substitute.For<BlobContainerClient>();
        containerClient
            .GetBlobsAsync(
                Arg.Any<BlobTraits>(),
                Arg.Any<BlobStates>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                AsyncPageable<BlobItem>.FromPages([
                    Page<BlobItem>.FromValues([item1, item2], null, Substitute.For<Response>()),
                ])
            );
        containerClient.GetBlobClient(_BlobPrefix + id1).Returns(client1);
        containerClient.GetBlobClient(_BlobPrefix + id2).Returns(client2);

        var serviceClient = Substitute.For<BlobServiceClient>();
        serviceClient.GetBlobContainerClient(_ContainerName).Returns(containerClient);

        var store = new TusAzureStore(
            serviceClient,
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            timeProvider: timeProvider
        );

        using var cts = new CancellationTokenSource();
        var visited = 0;

        // when
        var act = async () =>
            await store.RemoveExpiredUploadsAsync(
                async (_, ct) =>
                {
                    visited++;
                    await cts.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                },
                cts.Token
            );

        // then - cancellation propagates and neither blob is deleted
        await act.Should().ThrowAsync<OperationCanceledException>();
        visited.Should().Be(1);
        await client1
            .DidNotReceive()
            .DeleteIfExistsAsync(
                Arg.Any<DeleteSnapshotsOption>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            );
        await client2
            .DidNotReceive()
            .DeleteIfExistsAsync(
                Arg.Any<DeleteSnapshotsOption>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_complete_pipe_reader_when_append_fails_before_first_read_or_after_advance_to()
    {
        // given - (1) missing blob fails before the first PipeReader.ReadAsync
        var missingId = Guid.NewGuid().ToString("N");
        var missingBlobName = _BlobPrefix + missingId;
        var missingBlobClient = _CreateBlobClient(missingBlobName);
        missingBlobClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Response<BlobProperties>>(new RequestFailedException(404, "BlobNotFound")));

        var missingStore = _CreateStore(
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            missingBlobClient,
            _CreateBlockBlobClient(missingBlobName)
        );

        var pipe1 = new Pipe();
        await pipe1.Writer.WriteAsync(new byte[8], AbortToken);
        await pipe1.Writer.CompleteAsync();
        var reader1 = new CompletionTrackingPipeReader(pipe1.Reader);

        // when & then (1)
        var missingAct = async () => await missingStore.AppendDataAsync(missingId, reader1, AbortToken);
        await missingAct.Should().ThrowAsync<TusStoreException>();
        reader1.Completed.Should().BeTrue();

        // given - (2) PipeReader reads and calls AdvanceTo, then StageBlockAsync fails on the final partial block
        var fileId = Guid.NewGuid().ToString("N");
        var blobName = _BlobPrefix + fileId;
        var blobClient = _CreateBlobClient(blobName);
        var blockBlobClient = _CreateBlockBlobClient(blobName);

        _SetupEmptyUpload(blobClient, blockBlobClient, uploadLength: 100);
        blockBlobClient
            .StageBlockAsync(
                Arg.Any<string>(),
                Arg.Any<Stream>(),
                Arg.Any<BlockBlobStageBlockOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<Response<BlockInfo>>(new RequestFailedException(500, "StageFailed")));

        var store = _CreateStore(
            new TusAzureStoreOptions { ContainerName = _ContainerName, BlobPrefix = _BlobPrefix },
            blobClient,
            blockBlobClient
        );

        var pipe2 = new Pipe();
        await pipe2.Writer.WriteAsync(new byte[16], AbortToken);
        await pipe2.Writer.CompleteAsync();
        var reader2 = new CompletionTrackingPipeReader(pipe2.Reader);

        // when & then (2) - reader is still completed despite AdvanceTo already having consumed the read
        var stageAct = async () => await store.AppendDataAsync(fileId, reader2, AbortToken);
        await stageAct.Should().ThrowAsync<RequestFailedException>();
        reader2.Completed.Should().BeTrue();
    }

    private static TusAzureStore _CreateStore(
        TusAzureStoreOptions options,
        BlobClient blobClient,
        BlockBlobClient blockBlobClient
    )
    {
        var containerClient = new RoutingBlobContainerClient(_ => blobClient, _ => blockBlobClient);

        var serviceClient = Substitute.For<BlobServiceClient>();
        serviceClient.GetBlobContainerClient(options.ContainerName).Returns(containerClient);

        return new TusAzureStore(serviceClient, options);
    }

    private sealed class RoutingBlobContainerClient(
        Func<string, BlobClient> getBlob,
        Func<string, BlockBlobClient> getBlockBlob
    ) : BlobContainerClient
    {
        public override BlobClient GetBlobClient(string blobName) => getBlob(blobName);

        protected override BlockBlobClient GetBlockBlobClientCore(string blobName) => getBlockBlob(blobName);
    }

    private static BlobClient _CreateBlobClient(string blobName)
    {
        var client = Substitute.For<BlobClient>();
        client.Name.Returns(blobName);
        client.Uri.Returns(new Uri($"https://example.invalid/{_ContainerName}/{blobName}"));
        return client;
    }

    private static BlockBlobClient _CreateBlockBlobClient(string blobName)
    {
        var client = Substitute.For<BlockBlobClient>();
        client.Name.Returns(blobName);
        client.Uri.Returns(new Uri($"https://example.invalid/{_ContainerName}/{blobName}"));
        return client;
    }

    private static void _SetupEmptyUpload(BlobClient blobClient, BlockBlobClient blockBlobClient, long? uploadLength)
    {
        var meta = TusAzureMetadata.FromTus(null);
        meta.UploadLength = uploadLength;

        blobClient
            .GetPropertiesAsync(Arg.Any<BlobRequestConditions?>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobProperties(
                            eTag: new ETag("\"etag-1\""),
                            contentLength: 0,
                            metadata: meta.ToAzure()
                        ),
                        Substitute.For<Response>()
                    )
                )
            );

        blobClient
            .SetMetadataAsync(
                Arg.Any<IDictionary<string, string>>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobInfo(new ETag("\"etag-2\""), DateTimeOffset.UnixEpoch),
                        Substitute.For<Response>()
                    )
                )
            );

        blockBlobClient
            .GetBlockListAsync(
                BlockListTypes.Committed,
                Arg.Any<string?>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(Response.FromValue(BlobsModelFactory.BlockList([], []), Substitute.For<Response>()))
            );

        blockBlobClient
            .StageBlockAsync(
                Arg.Any<string>(),
                Arg.Any<Stream>(),
                Arg.Any<byte[]?>(),
                Arg.Any<BlobRequestConditions?>(),
                Arg.Any<IProgress<long>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    Response.FromValue(BlobsModelFactory.BlockInfo([], null, null, null), Substitute.For<Response>())
                )
            );

        blockBlobClient
            .CommitBlockListAsync(
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<CommitBlockListOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    Response.FromValue(
                        BlobsModelFactory.BlobContentInfo(
                            new ETag("\"etag-2\""),
                            DateTimeOffset.UnixEpoch,
                            null,
                            null,
                            null,
                            null,
                            0
                        ),
                        Substitute.For<Response>()
                    )
                )
            );
    }

    private sealed class CompletionTrackingPipeReader(PipeReader inner) : PipeReader
    {
        public bool Completed { get; private set; }

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) =>
            inner.AdvanceTo(consumed, examined);

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            Completed = true;
            inner.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            Completed = true;
            return inner.CompleteAsync(exception);
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            inner.ReadAsync(cancellationToken);

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
    }
}
