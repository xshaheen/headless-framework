// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.Aws;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class AwsBlobStorageEngineTests : TestBase
{
    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();

    // SigV4 presigning is local, so a real client shows what the SDK puts in the URL without a server round trip. The
    // storage owns the client and disposes it.
    private static AwsBlobStorage _CreateSigningSut(
        TimeProvider? timeProvider = null,
        string? authenticationRegion = null
    )
    {
        var config = new AmazonS3Config { ServiceURL = "http://localhost:9000", ForcePathStyle = true };

        if (authenticationRegion is not null)
        {
            config.AuthenticationRegion = authenticationRegion;
        }

#pragma warning disable CA2000 // False positive: AwsBlobStorage takes ownership of the client and disposes it in DisposeAsync.
        return new AwsBlobStorage(
            new AmazonS3Client(new BasicAWSCredentials("access", "secret"), config),
            new MimeTypeProvider(),
            timeProvider ?? TimeProvider.System,
            new OptionsWrapper<AwsBlobStorageOptions>(new AwsBlobStorageOptions()),
            new AwsBlobNamingNormalizer()
        );
#pragma warning restore CA2000
    }

    private AwsBlobStorage _CreateSut(AwsBlobStorageOptions? options = null)
    {
        var wrapper = new OptionsWrapper<AwsBlobStorageOptions>(options ?? new AwsBlobStorageOptions());

        return new AwsBlobStorage(
            _s3,
            new MimeTypeProvider(),
            TimeProvider.System,
            wrapper,
            new AwsBlobNamingNormalizer()
        );
    }

    [Fact]
    public async Task upload_does_not_create_a_missing_bucket()
    {
        // The data plane never auto-creates a missing top-level container; it only writes the object.
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("hello"u8.ToArray());
        await sut.UploadAsync(new BlobLocation("bucket", "file.txt"), stream, cancellationToken: AbortToken);

        await _s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, AbortToken);
        await _s3.ReceivedWithAnyArgs(1).PutObjectAsync(default!, AbortToken);
    }

    [Fact]
    public async Task upload_normalizes_bucket_and_preserves_object_key_path()
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("hi"u8.ToArray());
        await sut.UploadAsync(
            new BlobLocation("My-Bucket", "Reports", "Q1.pdf"),
            stream,
            cancellationToken: AbortToken
        );

        // Two-tier naming: the container is lowercased by NormalizeContainerName; the sub-path and blob name are
        // preserved because AwsBlobNamingNormalizer.NormalizeBlobName is validate-only.
        captured.Should().NotBeNull();
        captured!.BucketName.Should().Be("my-bucket");
        captured.Key.Should().Be("Reports/Q1.pdf");
    }

    [Fact]
    public async Task upload_prefers_explicit_content_type_over_key_extension()
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("{}"u8.ToArray());
        await sut.UploadAsync(
            new BlobLocation("bucket", "reports", "q1"),
            stream,
            contentType: "application/json",
            cancellationToken: AbortToken
        );

        captured.Should().NotBeNull();
        captured!.ContentType.Should().Be("application/json");
    }

    [Fact]
    public async Task upload_derives_content_type_from_key_extension_when_not_given()
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("%PDF"u8.ToArray());
        await sut.UploadAsync(new BlobLocation("bucket", "reports", "q1.pdf"), stream, cancellationToken: AbortToken);

        captured.Should().NotBeNull();
        captured!.ContentType.Should().Be("application/pdf");
    }

    [Fact]
    public async Task bulk_upload_returns_results_aligned_to_input_blob_order_under_failures()
    {
        // Blobs at even indices are configured to fail, odd indices to succeed. results[i] must describe
        // blobs[i] regardless of the order the parallel upload bodies happen to start under MaxBulkParallelism.
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var key = ci.Arg<PutObjectRequest>().Key;

                return key.StartsWith("fail-", StringComparison.Ordinal)
                    ? Task.FromException<PutObjectResponse>(new AmazonS3Exception(key))
                    : Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });
            });

        var sut = _CreateSut();

        var blobs = Enumerable
            .Range(0, 50)
            .Select(i => new BlobUploadRequest(
                $"{(i % 2 == 0 ? "fail" : "ok")}-{i:000}.txt",
                new MemoryStream("x"u8.ToArray())
            ))
            .ToList();

        var results = await sut.BulkUploadAsync("bucket", blobs, AbortToken);

        results.Should().HaveCount(blobs.Count);

        for (var i = 0; i < blobs.Count; i++)
        {
            var expectedFailure = i % 2 == 0;

            results[i]
                .Result.IsFailure.Should()
                .Be(expectedFailure, "result at index {0} must describe blobs[{0}] ({1})", i, blobs[i].Path);

            // Every result correlates to its own blob by identity (the new contract), not merely by position.
            results[i].Path.Should().Be(blobs[i].Path);

            if (expectedFailure)
            {
                // The carried error must be the one raised for *this* blob, proving slot alignment.
                results[i].Result.Error.Message.Should().Be(blobs[i].Path);
            }
        }
    }

    [Fact]
    public async Task bulk_upload_propagates_cancellation()
    {
        // Cooperative caller cancellation: the caller's token fires mid-flight and the SDK throws an OCE carrying
        // it. Only that shape aborts the batch — a foreign/token-less OCE is a per-item failure (see
        // bulk_upload_records_backend_timeout_cancellation_as_that_items_failure).
        using var cts = new CancellationTokenSource();

        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();

                return await Task.FromException<PutObjectResponse>(new OperationCanceledException(cts.Token));
            });

        var sut = _CreateSut();
        IReadOnlyCollection<BlobUploadRequest> blobs = [new("cancel.txt", new MemoryStream("x"u8.ToArray()))];

        var act = async () => await sut.BulkUploadAsync("bucket", blobs, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task bulk_upload_records_backend_timeout_cancellation_as_that_items_failure()
    {
        // A token-less TaskCanceledException is a backend-internal timeout (HttpClient's shape), not the caller's
        // cancellation: it must fail only the item it hit, leaving the rest of the batch to complete.
        using var cts = new CancellationTokenSource();

        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.Arg<PutObjectRequest>().Key, "timeout.txt", StringComparison.Ordinal)
                    ? Task.FromException<PutObjectResponse>(new TaskCanceledException())
                    : Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK })
            );

        var sut = _CreateSut();

        IReadOnlyCollection<BlobUploadRequest> blobs =
        [
            new("timeout.txt", new MemoryStream("x"u8.ToArray())),
            new("ok.txt", new MemoryStream("x"u8.ToArray())),
        ];

        var results = await sut.BulkUploadAsync("bucket", blobs, cts.Token);

        results.Should().HaveCount(2);
        results[0].Path.Should().Be("timeout.txt");
        results[0].Result.IsFailure.Should().BeTrue();
        results[0].Result.Error.Should().BeOfType<TaskCanceledException>();
        results[1].Path.Should().Be("ok.txt");
        results[1].Result.Value.Should().BeTrue();
    }

    [Fact]
    public async Task bulk_delete_uses_s3_batch_delete_and_maps_delete_errors()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var key = ci.ArgAt<string>(1);

                return string.Equals(key, "absent.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(
                        new AmazonS3Exception("not found") { StatusCode = HttpStatusCode.NotFound }
                    )
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });
            });

        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var keys = ci.Arg<DeleteObjectsRequest>().Objects.ConvertAll(static item => item.Key);

                return new DeleteObjectsResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    DeletedObjects =
                    [
                        .. keys.Where(static key => string.Equals(key, "ok.txt", StringComparison.Ordinal))
                            .Select(static key => new DeletedObject { Key = key }),
                    ],
                    DeleteErrors =
                    [
                        .. keys.Where(static key => string.Equals(key, "fail.txt", StringComparison.Ordinal))
                            .Select(static key => new DeleteError
                            {
                                Key = key,
                                Code = "InternalError",
                                Message = "transient",
                            }),
                    ],
                };
            });

        var sut = _CreateSut();

        var results = await sut.BulkDeleteAsync(
            "bucket",
            ["ok.txt", "fail.txt", "absent.txt", "../escape.txt"],
            AbortToken
        );

        results.Should().HaveCount(4);
        results[0].Path.Should().Be("ok.txt");
        results[0].Result.Value.Should().BeTrue();
        results[1].Path.Should().Be("fail.txt");
        results[1].Result.IsFailure.Should().BeTrue();
        results[2].Path.Should().Be("absent.txt");
        results[2].Result.Value.Should().BeFalse();
        results[3].Path.Should().Be("../escape.txt");
        results[3].Location.Should().BeNull();
        results[3].Result.IsFailure.Should().BeTrue();

        await _s3.Received(1)
            .DeleteObjectsAsync(
                Arg.Is<DeleteObjectsRequest>(request =>
                    request.BucketName == "bucket"
                    && request.Objects.Count == 2
                    && request.Objects.Exists(static item => item.Key == "ok.txt")
                    && request.Objects.Exists(static item => item.Key == "fail.txt")
                ),
                Arg.Any<CancellationToken>()
            );
        await _s3.ReceivedWithAnyArgs(3).GetObjectMetadataAsync(default!, default!, AbortToken);
        await _s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, AbortToken);
    }

    [Fact]
    public async Task bulk_delete_propagates_cancellation()
    {
        // Cooperative caller cancellation, mirroring bulk_upload_propagates_cancellation: the OCE carries the
        // caller's fired token.
        using var cts = new CancellationTokenSource();

        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();

                return await Task.FromException<DeleteObjectsResponse>(new OperationCanceledException(cts.Token));
            });

        var sut = _CreateSut();

        var act = async () => await sut.BulkDeleteAsync("bucket", ["cancel.txt"], cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task delete_all_counts_objects_deleted_on_the_partial_failure_retry()
    {
        // A single listing page of five matching objects: three that delete on the first pass, two that fail
        // and only succeed on the one-time retry.
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    IsTruncated = false,
                    S3Objects =
                    [
                        new() { Key = "ok-0" },
                        new() { Key = "ok-1" },
                        new() { Key = "ok-2" },
                        new() { Key = "fail-0" },
                        new() { Key = "fail-1" },
                    ],
                }
            );

        // First DeleteObjects (all five keys) reports a partial failure — three deleted, two errored. The retry,
        // issued only for the two "fail-" keys, then deletes them. Branch on the request content (like
        // bulk_upload_returns_results_aligned_to_input_blob_order_under_failures) instead of relying on call order.
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var requestedKeys = (ci.Arg<DeleteObjectsRequest>().Objects ?? [])
                    .Select(o => o.Key)
                    .Where(k => k is not null)
                    .Select(k => k!)
                    .ToList();

                var isRetry = requestedKeys.TrueForAll(k => k.StartsWith("fail-", StringComparison.Ordinal));

                if (isRetry)
                {
                    // Retry deletes the previously-failed objects successfully, leaving no remaining errors.
                    return Task.FromResult(
                        new DeleteObjectsResponse
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            DeletedObjects = requestedKeys.ConvertAll(k => new DeletedObject { Key = k }),
                        }
                    );
                }

                return Task.FromResult(
                    new DeleteObjectsResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK,
                        DeletedObjects =
                        [
                            .. requestedKeys
                                .Where(k => k.StartsWith("ok-", StringComparison.Ordinal))
                                .Select(k => new DeletedObject { Key = k }),
                        ],
                        DeleteErrors =
                        [
                            .. requestedKeys
                                .Where(k => k.StartsWith("fail-", StringComparison.Ordinal))
                                .Select(k => new DeleteError
                                {
                                    Key = k,
                                    Code = "InternalError",
                                    Message = "transient",
                                }),
                        ],
                    }
                );
            });

        var sut = _CreateSut();

        var deleted = await sut.DeleteAllAsync(new BlobQuery("bucket"), AbortToken);

        // 3 deleted on the first pass + 2 deleted on the retry. The retry deletions must be included in the
        // returned total — the contract returns the number actually deleted, not just the first-pass successes.
        deleted.Should().Be(5);

        // Exactly the initial bulk delete plus a single retry for the failed keys.
        await _s3.ReceivedWithAnyArgs(2).DeleteObjectsAsync(default!, AbortToken);
    }

    [Fact]
    public async Task delete_all_throws_when_retry_still_reports_failures()
    {
        // A single listing page of three matching objects: one that deletes on the first pass, two that fail on
        // both the first pass and the one-time retry.
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    IsTruncated = false,
                    S3Objects = [new() { Key = "ok-0" }, new() { Key = "fail-0" }, new() { Key = "fail-1" }],
                }
            );

        // Both delete passes report the "fail-" keys as DeleteErrors, so the retry exhausts and the contract's
        // "attempt all, then throw one AggregateException carrying the per-key failures" shape must kick in.
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var requestedKeys = (ci.Arg<DeleteObjectsRequest>().Objects ?? [])
                    .Select(o => o.Key)
                    .Where(k => k is not null)
                    .Select(k => k!)
                    .ToList();

                return Task.FromResult(
                    new DeleteObjectsResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK,
                        DeletedObjects =
                        [
                            .. requestedKeys
                                .Where(k => k.StartsWith("ok-", StringComparison.Ordinal))
                                .Select(k => new DeletedObject { Key = k }),
                        ],
                        DeleteErrors =
                        [
                            .. requestedKeys
                                .Where(k => k.StartsWith("fail-", StringComparison.Ordinal))
                                .Select(k => new DeleteError
                                {
                                    Key = k,
                                    Code = "AccessDenied",
                                    Message = "persistent",
                                }),
                        ],
                    }
                );
            });

        var sut = _CreateSut();

        var act = async () => await sut.DeleteAllAsync(new BlobQuery("bucket"), AbortToken);

        // One aggregated failure per still-failing key, each naming the key so callers can act on the residue.
        var assertion = await act.Should()
            .ThrowAsync<AggregateException>()
            .WithMessage("DeleteAllAsync failed for 2 blob(s).*");

        assertion.Which.InnerExceptions.Should().HaveCount(2);
        assertion.Which.InnerExceptions.Select(static e => e.Message).Should().Contain(m => m.Contains("fail-0"));
        assertion.Which.InnerExceptions.Select(static e => e.Message).Should().Contain(m => m.Contains("fail-1"));

        // The initial bulk delete plus the single retry for the failed keys — attempt-all, no premature abort.
        await _s3.ReceivedWithAnyArgs(2).DeleteObjectsAsync(default!, AbortToken);
    }

    [Fact]
    public async Task move_rejects_occupied_destination_without_copying_or_deleting()
    {
        // Reject-occupied: when the destination already exists, Move returns false and touches nothing — no copy,
        // no source delete, so a pre-existing destination can never be lost by a move.
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        var moved = await sut.MoveAsync(
            new BlobLocation("bucket", "source.txt"),
            new BlobLocation("bucket", "target.txt"),
            AbortToken
        );

        moved.Should().BeFalse();
        await _s3.DidNotReceiveWithAnyArgs().CopyObjectAsync(default!, AbortToken);
        await _s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, AbortToken);
    }

    [Fact]
    public async Task move_rolls_back_destination_copy_when_source_delete_throws()
    {
        // Destination reads as absent so the move passes the reject-occupied pre-check and proceeds to copy+delete;
        // the source reads as intact so the post-fault re-check confirms rolling back cannot lose data.
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.ArgAt<string>(1), "target.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(
                        new AmazonS3Exception("not found") { StatusCode = HttpStatusCode.NotFound }
                    )
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            );

        // The copy reads the source's size and version first; a small source takes the single CopyObject.
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectMetadataResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 16,
                    ETag = "\"source-etag\"",
                }
            );

        _s3.CopyObjectAsync(Arg.Any<CopyObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CopyObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var deleteError = new AmazonS3Exception("delete failed");

        _s3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var request = ci.Arg<DeleteObjectRequest>();

                return string.Equals(request.Key, "source.txt", StringComparison.Ordinal)
                    ? Task.FromException<DeleteObjectResponse>(deleteError)
                    : Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.OK });
            });

        var sut = _CreateSut();

        var act = async () =>
            await sut.MoveAsync(
                new BlobLocation("bucket", "source.txt"),
                new BlobLocation("bucket", "target.txt"),
                AbortToken
            );

        await act.Should().ThrowAsync<AmazonS3Exception>().WithMessage("delete failed");
        await _s3.Received(1)
            .DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.BucketName == "bucket" && request.Key == "target.txt"),
                Arg.Is<CancellationToken>(token => token == CancellationToken.None)
            );
    }

    [Fact]
    public async Task move_keeps_destination_and_returns_true_when_source_delete_reports_non_success()
    {
        // Destination reads as absent so the move passes the reject-occupied pre-check and proceeds to copy+delete.
        // The source delete completes without throwing but reports a non-2xx status — AwsBlobStorage maps that to
        // the helper's delete-false branch (source already absent / concurrent-delete race): the destination
        // already holds the data, so the move is complete. No rollback, no source re-check.
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.ArgAt<string>(1), "target.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(
                        new AmazonS3Exception("not found") { StatusCode = HttpStatusCode.NotFound }
                    )
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            );

        // The copy reads the source's size and version first; a small source takes the single CopyObject.
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectMetadataResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 16,
                    ETag = "\"source-etag\"",
                }
            );

        _s3.CopyObjectAsync(Arg.Any<CopyObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CopyObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        _s3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.InternalServerError });

        var sut = _CreateSut();

        var moved = await sut.MoveAsync(
            new BlobLocation("bucket", "source.txt"),
            new BlobLocation("bucket", "target.txt"),
            AbortToken
        );

        moved.Should().BeTrue();

        // Exactly one delete — the source. The destination copy is kept: no rollback delete of target.txt.
        await _s3.Received(1).DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>());
        await _s3.Received(1)
            .DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.BucketName == "bucket" && request.Key == "source.txt"),
                Arg.Any<CancellationToken>()
            );

        // The delete-false branch never re-checks the source: besides the destination pre-check, only the copy's
        // own source read (a request-overload HEAD) touches metadata.
        await _s3.Received(1).GetObjectMetadataAsync("bucket", "target.txt", Arg.Any<CancellationToken>());
        await _s3.DidNotReceive().GetObjectMetadataAsync("bucket", "source.txt", Arg.Any<CancellationToken>());
        await _s3.Received(1)
            .GetObjectMetadataAsync(
                Arg.Is<GetObjectMetadataRequest>(request => request.Key == "source.txt"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task exists_returns_false_when_bucket_missing()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("no such bucket") { StatusCode = HttpStatusCode.NotFound });

        var sut = _CreateSut();

        (await sut.ExistsAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task get_blob_info_returns_null_when_bucket_missing()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("no such bucket") { StatusCode = HttpStatusCode.NotFound });

        var sut = _CreateSut();

        (await sut.GetBlobInfoAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task get_blob_info_converts_unspecified_last_modified_to_utc()
    {
        // S3 always reports Last-Modified in UTC, but the AWS SDK hands it back with DateTimeKind.Unspecified
        // (aws/aws-sdk-net#1224, #1885). new DateTimeOffset(DateTime) treats an Unspecified value as LOCAL and
        // applies the host's UTC offset, so on a non-UTC host (e.g. CI running under TZ=Africa/Cairo) the
        // timestamp would silently shift by that offset. Modified must always come back with Offset zero, and its
        // UTC instant must equal the raw wall-clock value S3 sent rather than that value shifted by the host's
        // local offset.
        var lastModified = new DateTime(2026, 3, 1, 10, 30, 0, DateTimeKind.Unspecified);

        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK, LastModified = lastModified });

        var sut = _CreateSut();

        var info = await sut.GetBlobInfoAsync(new BlobLocation("bucket", "file.txt"), AbortToken);

        info.Should().NotBeNull();
        info!.Modified.Offset.Should().Be(TimeSpan.Zero);
        info.Modified.UtcDateTime.Should().Be(DateTime.SpecifyKind(lastModified, DateTimeKind.Utc));
    }

    [Fact]
    public async Task list_converts_unspecified_last_modified_to_utc()
    {
        // Same defect as get_blob_info_converts_unspecified_last_modified_to_utc, reached through the listing
        // path's _ToBlobInfo conversion (ListObjectsV2's S3Object.LastModified) instead of the HEAD/metadata path.
        var lastModified = new DateTime(2026, 3, 1, 10, 30, 0, DateTimeKind.Unspecified);

        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    IsTruncated = false,
                    S3Objects =
                    [
                        new()
                        {
                            Key = "file.txt",
                            Size = 10,
                            LastModified = lastModified,
                        },
                    ],
                }
            );

        var sut = _CreateSut();

        var page = await sut.ListAsync(new BlobQuery("bucket"), AbortToken);

        page.Items.Should().ContainSingle();
        page.Items[0].Modified.Offset.Should().Be(TimeSpan.Zero);
        page.Items[0].Modified.UtcDateTime.Should().Be(DateTime.SpecifyKind(lastModified, DateTimeKind.Utc));
    }

    [Fact]
    public async Task open_read_stream_forwards_the_length_and_content_type_from_the_get_response()
    {
        using var response = new GetObjectResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            ResponseStream = new MemoryStream("hello"u8.ToArray()),
            ContentLength = 5,
        };
        response.Headers.ContentType = "text/plain";
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>()).Returns(response);

        var sut = _CreateSut();

        await using var result = await sut.OpenReadStreamAsync(new BlobLocation("bucket", "file.txt"), AbortToken);

        result.Should().NotBeNull();
        result.ContentLength.Should().Be(5);
        result.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public async Task open_read_stream_returns_null_when_bucket_missing()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("no such bucket") { StatusCode = HttpStatusCode.NotFound });

        var sut = _CreateSut();

        (await sut.OpenReadStreamAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task presigned_download_throws_on_non_positive_expiry()
    {
        var sut = _CreateSut();

        var act = async () =>
            await sut.GetPresignedDownloadUrlAsync(
                new BlobLocation("bucket", "file.txt"),
                TimeSpan.Zero,
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void implements_presigned_url_capability()
    {
        _CreateSut().Should().BeAssignableTo<IPresignedUrlBlobStorage>();
    }

    [Fact]
    public async Task presigned_download_url_uses_get_verb_for_the_blob()
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-get");

        var sut = _CreateSut();

        var url = await sut.GetPresignedDownloadUrlAsync(
            new BlobLocation("bucket", "file.txt"),
            TimeSpan.FromMinutes(15),
            cancellationToken: AbortToken
        );

        url.Should().Be(new Uri("https://example.com/signed-get"));
        await _s3.Received(1)
            .GetPreSignedURLAsync(
                Arg.Is<GetPreSignedUrlRequest>(r =>
                    r.Verb == HttpVerb.GET
                    && r.BucketName == "bucket"
                    && r.Key == "file.txt"
                    // Expires is the absolute deadline: roughly now + the requested 15-minute window.
                    && r.Expires > DateTime.UtcNow.AddMinutes(14)
                    && r.Expires < DateTime.UtcNow.AddMinutes(16)
                )
            );
    }

    [Fact]
    public async Task presigned_upload_url_uses_put_verb_for_the_blob()
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-put");

        var sut = _CreateSut();

        var url = await sut.GetPresignedUploadUrlAsync(
            new BlobLocation("bucket", "file.txt"),
            TimeSpan.FromMinutes(15),
            cancellationToken: AbortToken
        );

        url.Should().Be(new Uri("https://example.com/signed-put"));
        await _s3.Received(1)
            .GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.Verb == HttpVerb.PUT && r.Key == "file.txt"));
    }

    [Fact]
    public async Task presigned_upload_url_signs_the_constrained_content_type()
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-put");

        var sut = _CreateSut();

        await sut.GetPresignedUploadUrlAsync(
            new BlobLocation("bucket", "report.pdf"),
            TimeSpan.FromMinutes(15),
            new PresignedUploadConstraints { ContentType = "application/pdf" },
            AbortToken
        );

        await _s3.Received(1)
            .GetPreSignedURLAsync(
                Arg.Is<GetPreSignedUrlRequest>(r => r.Verb == HttpVerb.PUT && r.ContentType == "application/pdf")
            );
    }

    [Fact]
    public async Task presigned_upload_url_includes_content_type_in_the_signed_headers()
    {
        // SigV4 presigning is local, so a real client proves the SDK signs the header without a server round trip.
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials("access", "secret"),
            new AmazonS3Config { ServiceURL = "http://localhost:9000", ForcePathStyle = true }
        );
        await using var sut = new AwsBlobStorage(
            s3,
            new MimeTypeProvider(),
            TimeProvider.System,
            new OptionsWrapper<AwsBlobStorageOptions>(new AwsBlobStorageOptions()),
            new AwsBlobNamingNormalizer()
        );

        var url = await sut.GetPresignedUploadUrlAsync(
            new BlobLocation("bucket", "report.pdf"),
            TimeSpan.FromMinutes(15),
            new PresignedUploadConstraints { ContentType = "application/pdf" },
            AbortToken
        );

        var signedHeaders = System.Web.HttpUtility.ParseQueryString(url.Query)["X-Amz-SignedHeaders"];
        signedHeaders.Should().NotBeNull();
        signedHeaders!.Split(';').Should().Contain("content-type");
    }

    [Fact]
    public async Task presigned_upload_url_ignores_a_max_length_it_cannot_enforce()
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-put");

        var sut = _CreateSut();

        var url = await sut.GetPresignedUploadUrlAsync(
            new BlobLocation("bucket", "report.pdf"),
            TimeSpan.FromMinutes(15),
            new PresignedUploadConstraints { ContentType = "application/pdf", MaxLength = 1024 },
            AbortToken
        );

        url.Should().Be(new Uri("https://example.com/signed-put"));
        await _s3.Received(1)
            .GetPreSignedURLAsync(Arg.Is<GetPreSignedUrlRequest>(r => r.ContentType == "application/pdf"));
    }

    [Fact]
    public async Task presigned_download_url_signs_the_response_header_overrides()
    {
        // given
        await using var sut = _CreateSigningSut();
        const string fileName = "تقرير مارس.pdf";

        // when
        var url = await sut.GetPresignedDownloadUrlAsync(
            new BlobLocation("bucket", "report.bin"),
            TimeSpan.FromMinutes(15),
            new PresignedDownloadOptions { FileName = fileName, ContentType = "application/pdf" },
            AbortToken
        );

        // then
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        query["response-content-type"].Should().Be("application/pdf");
        var disposition = query["response-content-disposition"];
        disposition.Should().Be(BlobStorageHelpers.BuildAttachmentContentDisposition(fileName));
        System.Net.Http.Headers.ContentDispositionHeaderValue.Parse(disposition!).FileNameStar.Should().Be(fileName);
    }

    [Fact]
    public async Task presigned_download_url_carries_no_overrides_when_the_options_are_empty()
    {
        // given
        await using var sut = _CreateSigningSut();
        var location = new BlobLocation("bucket", "report.pdf");

        // when
        var withoutOptions = await sut.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(15),
            cancellationToken: AbortToken
        );
        var withEmptyOptions = await sut.GetPresignedDownloadUrlAsync(
            location,
            TimeSpan.FromMinutes(15),
            new PresignedDownloadOptions(),
            AbortToken
        );

        // then
        var keys = System.Web.HttpUtility.ParseQueryString(withoutOptions.Query).AllKeys;
        keys.Should().NotContain(key => key!.StartsWith("response-", StringComparison.Ordinal));
        System.Web.HttpUtility.ParseQueryString(withEmptyOptions.Query).AllKeys.Should().BeEquivalentTo(keys);
    }

    [Fact]
    public void reports_content_type_as_the_only_enforced_upload_constraint()
    {
        _CreateSut().SupportedUploadConstraints.Should().Be(PresignedUploadConstraintKinds.ContentType);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(2099)]
    public async Task presigned_urls_use_sdk_clock_when_time_provider_is_skewed(int fakeYear)
    {
        // given — FakeTimeProvider set either far in the past (year 2000) or > 7 days in the future (year 2099)
        // against a SigV4-only region where > 604800s throws ArgumentException.
        var fakeTimeProvider = new FakeTimeProvider(new DateTimeOffset(fakeYear, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var sut = _CreateSigningSut(fakeTimeProvider, authenticationRegion: "eu-central-1");
        var location = new BlobLocation("bucket", "report.pdf");
        var expiry = TimeSpan.FromMinutes(15);

        // when
        var downloadUrl = await sut.GetPresignedDownloadUrlAsync(location, expiry, cancellationToken: AbortToken);
        var uploadUrl = await sut.GetPresignedUploadUrlAsync(location, expiry, cancellationToken: AbortToken);

        // then
        foreach (var url in new[] { downloadUrl, uploadUrl })
        {
            var query = System.Web.HttpUtility.ParseQueryString(url.Query);
            query["X-Amz-Algorithm"].Should().Be("AWS4-HMAC-SHA256");
            var expiresSeconds = long.Parse(query["X-Amz-Expires"]!, CultureInfo.InvariantCulture);
            expiresSeconds.Should().BeInRange((long)expiry.TotalSeconds - 5, (long)expiry.TotalSeconds);
        }
    }
}
