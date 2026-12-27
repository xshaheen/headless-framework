// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Pipelines;
using System.Net;
using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using tusdotnet.Models;

namespace Tests.S3;

public sealed class TusS3StoreBehaviorTests : TestBase
{
    private const string _Bucket = "uploads-bucket";
    private const string _Prefix = "uploads/";
    private const int _MinPartSize = 5 * 1024 * 1024;

    private static TusS3StoreOptions _Options(
        TusS3Provider provider = TusS3Provider.Aws,
        TimeSpan? multipartLifetime = null
    ) =>
        new()
        {
            Bucket = _Bucket,
            Prefix = _Prefix,
            Provider = provider,
            PartSize = _MinPartSize,
            MaxPartSize = _MinPartSize,
            MultipartUploadLifetime = multipartLifetime,
        };

    [Fact]
    public async Task should_abort_multipart_uploads_and_delete_committing_finished_objects_during_bucket_purge()
    {
        // given - an in-progress multipart upload, a committing upload with a finished object, and a foreign upload
        var s3 = Substitute.For<IAmazonS3>();
        var aborted = new List<(string Key, string UploadId)>();
        var deleted = new List<string>();

        s3.ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.MaxKeys == 1), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response { S3Objects = [] });

        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r =>
                    string.Equals(r.Prefix, "uploads/.tus-completed/", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { S3Objects = [] });

        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => string.Equals(r.Prefix, "uploads/.tus/", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ListObjectsV2Response
                {
                    S3Objects =
                    [
                        new S3Object { Key = "uploads/.tus/in-progress/info" },
                        new S3Object { Key = "uploads/.tus/committing-id/info" },
                        new S3Object { Key = "uploads/.tus/.tenants/acme/tenant-id/info" },
                    ],
                }
            );

        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r =>
                    string.Equals(r.Prefix, "uploads/.tus-expiring/", StringComparison.Ordinal)
                ),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ListObjectsV2Response { S3Objects = [] });

        s3.ListMultipartUploadsAsync(Arg.Any<ListMultipartUploadsRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListMultipartUploadsResponse
                {
                    MultipartUploads =
                    [
                        new MultipartUpload { Key = "uploads/in-progress", UploadId = "mpu-1" },
                        new MultipartUpload { Key = "uploads/.tenants/acme/tenant-id", UploadId = "mpu-2" },
                        new MultipartUpload { Key = "uploads/foreign-mpu", UploadId = "mpu-foreign" },
                    ],
                }
            );

        s3.AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var req = ci.Arg<AbortMultipartUploadRequest>();
                aborted.Add((req.Key, req.UploadId));
                return new AbortMultipartUploadResponse();
            });

        s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var req = ci.Arg<DeleteObjectsRequest>();
                deleted.AddRange(req.Objects.Select(o => o.Key));
                return new DeleteObjectsResponse();
            });

        var provisioner = new TusS3BucketProvisioner(s3, _Options(), LoggerFactory);

        // when
        await provisioner.PurgeAsync(AbortToken);

        // then - store's active MPUs are aborted (foreign MPU untouched), and committing finished objects are deleted
        aborted
            .Should()
            .BeEquivalentTo([("uploads/in-progress", "mpu-1"), ("uploads/.tenants/acme/tenant-id", "mpu-2")]);
        deleted.Should().Contain("uploads/committing-id");
        deleted.Should().Contain("uploads/.tenants/acme/tenant-id");
        deleted.Should().NotContain("uploads/foreign-mpu");
    }

    [Fact]
    public async Task should_mark_upload_gone_when_completion_exhausts_part_numbers()
    {
        // given - a deferred upload with NextPartNumber already at 10,001 and a tail segment remaining
        var s3 = new InMemoryS3();
        var options = _Options();
        var keys = new TusS3Keys(options.NormalizedPrefix);
        var fileId = Guid.NewGuid().ToString("N");
        var segmentKey = keys.Segment(fileId, _MinPartSize, "nonce1");

        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = segmentKey,
                InputStream = new MemoryStream([1, 2, 3, 4]),
            },
            AbortToken
        );

        var state = new TusS3UploadState
        {
            UploadLength = null,
            Offset = _MinPartSize + 4,
            PartSize = _MinPartSize,
            MultipartUploadId = "upload-1",
            NextPartNumber = TusS3PartSize.MaxPartCount + 1,
            Parts = [new TusS3CommittedPart(1, "\"p1\"", _MinPartSize)],
            Segments = [new TusS3CommittedSegment(segmentKey, _MinPartSize, 4)],
        };

        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(fileId),
                InputStream = new MemoryStream(state.ToJson()),
            },
            AbortToken
        );

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory);

        // when - finalizing length at Offset enters Completing and hits part-number exhaustion
        var act = async () => await store.SetUploadLengthAsync(fileId, _MinPartSize + 4, AbortToken);

        // then - throws TusStoreException AND marks the upload Gone
        await act.Should().ThrowAsync<TusStoreException>().WithMessage("*part number*");
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        var persisted = TusS3UploadState.FromJson(s3.Read(keys.Info(fileId)));
        persisted.Status.Should().Be(TusS3UploadStatus.Gone);
    }

    [Fact]
    public async Task should_treat_gone_and_multipart_lifetime_expired_uploads_as_missing_across_all_reads()
    {
        // given
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var s3 = new InMemoryS3();
        var options = _Options(provider: TusS3Provider.R2);
        var keys = new TusS3Keys(options.NormalizedPrefix);

        var goneId = Guid.NewGuid().ToString("N");
        var goneState = new TusS3UploadState
        {
            Status = TusS3UploadStatus.Gone,
            UploadLength = 100,
            Offset = 100,
            PartSize = _MinPartSize,
            Metadata = "filename Y2F0LnBuZw==",
            Concat = new TusS3ConcatInfo(TusS3ConcatKind.Partial),
            ExpiresAt = now.AddHours(1),
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(goneId),
                InputStream = new MemoryStream(goneState.ToJson()),
            },
            AbortToken
        );

        var expiredMpuId = Guid.NewGuid().ToString("N");
        var expiredMpuState = new TusS3UploadState
        {
            Status = TusS3UploadStatus.Active,
            UploadLength = 100,
            Offset = 50,
            PartSize = _MinPartSize,
            Metadata = "filename ZG9nLnBuZw==",
            Concat = new TusS3ConcatInfo(TusS3ConcatKind.Partial),
            ExpiresAt = now.AddDays(30),
            MultipartUploadId = "mpu-old",
            MultipartUploadCreatedAt = now.AddDays(-8), // past R2's 7-day abort window
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(expiredMpuId),
                InputStream = new MemoryStream(expiredMpuState.ToJson()),
            },
            AbortToken
        );

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory, timeProvider: clock);

        // when & then - both Gone and MPU-expired uploads read as missing across every reader,
        // and SetExpirationAsync does not rewrite their state
        foreach (var id in new[] { goneId, expiredMpuId })
        {
            (await store.FileExistAsync(id, AbortToken)).Should().BeFalse();
            (await store.GetUploadLengthAsync(id, AbortToken)).Should().BeNull();
            (await store.GetUploadOffsetAsync(id, AbortToken)).Should().Be(0);
            (await store.GetUploadMetadataAsync(id, AbortToken)).Should().BeNull();
            (await store.GetUploadConcatAsync(id, AbortToken)).Should().BeNull();
            (await store.GetExpirationAsync(id, AbortToken)).Should().BeNull();
            (await store.GetFileAsync(id, AbortToken)).Should().BeNull();

            var infoBefore = s3.Read(keys.Info(id));
            await store.SetExpirationAsync(id, now.AddDays(1), AbortToken);
            s3.Read(keys.Info(id)).Should().Equal(infoBefore);
        }
    }

    [Fact]
    public async Task should_reject_set_upload_length_when_multipart_upload_lifetime_passed()
    {
        // given - deferred upload past R2's 7-day multipart abort window
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var s3 = new InMemoryS3();
        var options = _Options(provider: TusS3Provider.R2);
        var keys = new TusS3Keys(options.NormalizedPrefix);
        var fileId = Guid.NewGuid().ToString("N");

        var state = new TusS3UploadState
        {
            UploadLength = null,
            Offset = _MinPartSize,
            PartSize = _MinPartSize,
            MultipartUploadId = "mpu-old",
            MultipartUploadCreatedAt = now.AddDays(-8),
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(fileId),
                InputStream = new MemoryStream(state.ToJson()),
            },
            AbortToken
        );

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory, timeProvider: clock);

        // when
        var act = async () => await store.SetUploadLengthAsync(fileId, _MinPartSize + 10, AbortToken);

        // then
        await act.Should().ThrowAsync<TusStoreException>().WithMessage("*does not exist*");
    }

    [Fact]
    public async Task should_treat_completing_upload_past_multipart_upload_lifetime_as_abandoned()
    {
        // given - a Completing upload with no ExpiresAtBeforeCompleting whose MPU passed R2's 7-day abort window
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var s3 = new InMemoryS3();
        var options = _Options(provider: TusS3Provider.R2);
        var keys = new TusS3Keys(options.NormalizedPrefix);
        var fileId = Guid.NewGuid().ToString("N");

        var state = new TusS3UploadState
        {
            Status = TusS3UploadStatus.Completing,
            UploadLength = _MinPartSize,
            Offset = _MinPartSize,
            PreFinalOffset = 0,
            PartSize = _MinPartSize,
            ExpiresAtBeforeCompleting = null,
            MultipartUploadId = "mpu-old",
            MultipartUploadCreatedAt = now.AddDays(-8),
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(fileId),
                InputStream = new MemoryStream(state.ToJson()),
            },
            AbortToken
        );

        // Make ListObjectsV2 return CommonPrefixes when Delimiter is "/"
        s3.Client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var req = ci.Arg<ListObjectsV2Request>();
                if (
                    string.Equals(req.Delimiter, "/", StringComparison.Ordinal)
                    && string.Equals(req.Prefix, keys.WorkingSetRoot, StringComparison.Ordinal)
                )
                {
                    return new ListObjectsV2Response
                    {
                        CommonPrefixes = [keys.WorkingSet(fileId)],
                        S3Objects = [],
                        IsTruncated = false,
                    };
                }

                return new ListObjectsV2Response
                {
                    S3Objects = s3.Exists(keys.Info(fileId)) ? [new S3Object { Key = keys.Info(fileId) }] : [],
                    IsTruncated = false,
                };
            });

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory, timeProvider: clock);

        // when
        var expired = (await store.GetExpiredFilesAsync(AbortToken)).ToList();
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then
        expired.Should().Contain(fileId);
        removed.Should().Be(1);
    }

    [Fact]
    public async Task should_propagate_cancellation_and_stop_claiming_uploads_in_remove_expired_uploads()
    {
        // given - two due retained uploads on the same listing page
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var s3 = new InMemoryS3();
        var options = _Options();
        var keys = new TusS3Keys(options.NormalizedPrefix);
        var id1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var id2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var dueAt = now.AddMinutes(-5);

        foreach (var id in new[] { id1, id2 })
        {
            var record = new TusS3CompletedRecord { UploadLength = 10, ExpiresAt = dueAt };
            await s3.Client.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = _Bucket,
                    Key = keys.CompletedRecord(id),
                    InputStream = new MemoryStream(record.ToJson()),
                },
                AbortToken
            );
            await s3.Client.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = _Bucket,
                    Key = keys.ExpiringMarker(id, dueAt),
                    InputStream = new MemoryStream([]),
                },
                AbortToken
            );
        }

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory, timeProvider: clock);
        using var cts = new CancellationTokenSource();
        var visited = 0;

        // when - callback cancels and throws OCE on the first upload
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

        // then - OCE propagates and the second upload is never claimed (RemovalClaimedAt stays null)
        await act.Should().ThrowAsync<OperationCanceledException>();
        visited.Should().Be(1);
        var secondRecord = TusS3CompletedRecord.FromJson(s3.Read(keys.CompletedRecord(id2)));
        secondRecord.RemovalClaimedAt.Should().BeNull();
    }

    [Fact]
    public async Task should_catch_real_amazon_s3_client_delete_objects_exception_and_invoke_create_failure()
    {
        // given - real AmazonS3Client talking to a stub HTTP handler returning S3's 200 partial-error XML
        const string responseXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <DeleteResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Deleted><Key>uploads/ok</Key></Deleted>
              <Error>
                <Key>uploads/refused</Key>
                <Code>AccessDenied</Code>
                <Message>Access Denied</Message>
              </Error>
            </DeleteResult>
            """;

        using var handler = new StubXmlHttpMessageHandler(responseXml);
        var config = new AmazonS3Config
        {
            RegionEndpoint = RegionEndpoint.USEast1,
            ServiceURL = "http://localhost:9000",
            ForcePathStyle = true,
            MaxErrorRetry = 0,
            HttpClientFactory = new SingleHandlerHttpClientFactory(handler),
        };
        using var realClient = new AmazonS3Client(new BasicAWSCredentials("test", "test"), config);

        // when
        var act = async () =>
            await TusS3Requests.DeleteKeysAsync(
                realClient,
                _Bucket,
                ["uploads/ok", "uploads/refused"],
                message => new InvalidOperationException("CUSTOM:" + message),
                AbortToken
            );

        // then - DeleteObjectsException is caught and mapped through createFailure instead of escaping raw
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("CUSTOM:*uploads/refused*AccessDenied*");
    }

    [Fact]
    public async Task should_complete_pipe_reader_when_s3_append_fails_before_first_read_or_after_advance_to()
    {
        // given - (1) missing file fails before first ReadAsync
        var s3 = new InMemoryS3();
        var store = new TusS3Store(s3.Client, _Options(), loggerFactory: LoggerFactory);
        var missingId = Guid.NewGuid().ToString("N");

        var pipe1 = new Pipe();
        await pipe1.Writer.WriteAsync(new byte[8], AbortToken);
        await pipe1.Writer.CompleteAsync();
        var reader1 = new CompletionTrackingPipeReader(pipe1.Reader);

        // when & then (1)
        var missingAct = async () => await store.AppendDataAsync(missingId, reader1, AbortToken);
        await missingAct.Should().ThrowAsync<TusStoreException>();
        reader1.Completed.Should().BeTrue();

        // given - (2) PipeReader reads and calls AdvanceTo, then flushing the buffered segment fails on S3 PutObject
        var existingId = Guid.NewGuid().ToString("N");
        var keys = new TusS3Keys(_Options().NormalizedPrefix);
        var state = new TusS3UploadState
        {
            UploadLength = 100,
            Offset = 0,
            PartSize = _MinPartSize,
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(existingId),
                InputStream = new MemoryStream(state.ToJson()),
            },
            AbortToken
        );

        s3.Client.PutObjectAsync(
                Arg.Is<PutObjectRequest>(r => r.Key != keys.Info(existingId)),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<PutObjectResponse>(new AmazonS3Exception("SegmentWriteFailed")));

        var pipe2 = new Pipe();
        await pipe2.Writer.WriteAsync(new byte[16], AbortToken);
        await pipe2.Writer.CompleteAsync();
        var reader2 = new CompletionTrackingPipeReader(pipe2.Reader);

        // when & then (2) - reader is still completed despite AdvanceTo already having consumed the read
        var writeAct = async () => await store.AppendDataAsync(existingId, reader2, AbortToken);
        await writeAct.Should().ThrowAsync<AmazonS3Exception>();
        reader2.Completed.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_read_body_when_part_writer_already_halted_in_start_async()
    {
        // given - an upload with two part-sized tail segments and MaxConcurrentPartUploads = 1; folding part 1
        // fails when part 2 awaits it inside StartAsync, and fallback segment write fails -> writer.Halted == true
        var s3 = new InMemoryS3();
        var options = _Options();
        options.MaxConcurrentPartUploads = 1;
        var keys = new TusS3Keys(options.NormalizedPrefix);
        var fileId = Guid.NewGuid().ToString("N");
        var segmentKey1 = keys.Segment(fileId, 0, "nonce1");
        var segmentKey2 = keys.Segment(fileId, _MinPartSize, "nonce2");

        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = segmentKey1,
                InputStream = new MemoryStream(new byte[_MinPartSize]),
            },
            AbortToken
        );
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = segmentKey2,
                InputStream = new MemoryStream(new byte[_MinPartSize]),
            },
            AbortToken
        );

        var state = new TusS3UploadState
        {
            UploadLength = _MinPartSize * 3L,
            Offset = _MinPartSize * 2L,
            PartSize = _MinPartSize,
            MultipartUploadId = "upload-1",
            NextPartNumber = 1,
            Segments =
            [
                new TusS3CommittedSegment(segmentKey1, 0, _MinPartSize),
                new TusS3CommittedSegment(segmentKey2, _MinPartSize, _MinPartSize),
            ],
        };
        await s3.Client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _Bucket,
                Key = keys.Info(fileId),
                InputStream = new MemoryStream(state.ToJson()),
            },
            AbortToken
        );

        // Folding the existing tail into part 1 fails, and writing a fallback segment also fails -> writer.Halted == true
        s3.FailPart = _ => InMemoryS3.Error(HttpStatusCode.InternalServerError, "InternalError");
        s3.FailPut = key =>
            key.Contains("/seg/", StringComparison.Ordinal)
                ? InMemoryS3.Error(HttpStatusCode.InternalServerError, "InternalError")
                : null;

        var store = new TusS3Store(s3.Client, options, loggerFactory: LoggerFactory);

        // when - Stream overload with a stream that throws if ReadAsync is ever invoked
        await using var stream = new ThrowingOnReadStream();
        var streamAct = async () => await store.AppendDataAsync(fileId, stream, AbortToken);

        // then - fails with storage refusal (AmazonS3Exception), never calling stream.ReadAsync
        await streamAct.Should().ThrowAsync<AmazonS3Exception>();
        stream.ReadCalled.Should().BeFalse();

        // when - PipeReader overload with a reader that tracks ReadAsync calls
        var reader = new ThrowingOnReadPipeReader();
        var pipeAct = async () => await store.AppendDataAsync(fileId, reader, AbortToken);

        // then - fails with storage refusal (AmazonS3Exception), never calling pipeReader.ReadAsync
        await pipeAct.Should().ThrowAsync<AmazonS3Exception>();
        reader.ReadCalled.Should().BeFalse();
    }

    private sealed class StubXmlHttpMessageHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
                }
            );
        }
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);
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

    private sealed class ThrowingOnReadStream : Stream
    {
        public bool ReadCalled { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalled = true;
            throw new InvalidOperationException("Body must not be read when writer already halted.");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalled = true;
            throw new InvalidOperationException("Body must not be read when writer already halted.");
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingOnReadPipeReader : PipeReader
    {
        public bool ReadCalled { get; private set; }

        public override void AdvanceTo(SequencePosition consumed) { }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }

        public override void CancelPendingRead() { }

        public override void Complete(Exception? exception = null) { }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            ReadCalled = true;
            throw new InvalidOperationException("Body must not be read when writer already halted.");
        }

        public override bool TryRead(out ReadResult result)
        {
            ReadCalled = true;
            throw new InvalidOperationException("Body must not be read when writer already halted.");
        }
    }
}
