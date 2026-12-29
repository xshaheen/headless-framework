// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Web;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Headless.Blobs;
using Headless.Blobs.S3;
using Headless.IO;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class S3BlobStorageEngineTests : TestBase
{
    private static readonly DateTime _UnspecifiedLastModified = new(2026, 3, 1, 10, 30, 0, DateTimeKind.Unspecified);

    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();

    // SigV4 presigning is local, so a real client shows what the SDK puts in the URL without a server round trip. The
    // storage owns the client and disposes it.
    private static S3BlobStorage _CreateSigningSut(
        TimeProvider? timeProvider = null,
        string? authenticationRegion = null
    )
    {
        var config = new AmazonS3Config { ServiceURL = "http://localhost:9000", ForcePathStyle = true };

        if (authenticationRegion is not null)
        {
            config.AuthenticationRegion = authenticationRegion;
        }

        return new S3BlobStorage(
            new AmazonS3Client(new BasicAWSCredentials("access", "secret"), config),
            new MimeTypeProvider(),
            timeProvider ?? TimeProvider.System,
            new OptionsWrapper<S3BlobStorageOptions>(new S3BlobStorageOptions()),
            new S3BlobNamingNormalizer()
        );
    }

    private S3BlobStorage _CreateSut(S3BlobStorageOptions? options = null) =>
        new(
            _s3,
            new MimeTypeProvider(),
            TimeProvider.System,
            new OptionsWrapper<S3BlobStorageOptions>(options ?? new S3BlobStorageOptions()),
            new S3BlobNamingNormalizer()
        );

    private static AmazonS3Exception _NotFound(string message = "not found") =>
        new(message) { StatusCode = HttpStatusCode.NotFound };

    private void _ArrangeListKeys(params string[] keys)
    {
        _s3.ListObjectsV2Async(default!, AbortToken)
            .ReturnsForAnyArgs(
                new ListObjectsV2Response
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    IsTruncated = false,
                    S3Objects = [.. keys.Select(static k => new S3Object { Key = k })],
                }
            );
    }

    private static Task<DeleteObjectsResponse> _BuildDeleteResult(
        DeleteObjectsRequest request,
        string errorCode,
        string errorMessage,
        bool succeedOnRetryOnly = false
    )
    {
        List<string> keys =
        [
            .. (request.Objects ?? [])
                .Select(static o => o.Key)
                .Where(static k => k is not null)
                .Select(static k => k!),
        ];

        if (succeedOnRetryOnly && keys.TrueForAll(static k => k.StartsWith("fail-", StringComparison.Ordinal)))
        {
            return Task.FromResult(
                new DeleteObjectsResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    DeletedObjects = keys.ConvertAll(static k => new DeletedObject { Key = k }),
                }
            );
        }

        var response = new DeleteObjectsResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            DeletedObjects =
            [
                .. keys.Where(static k => k.StartsWith("ok-", StringComparison.Ordinal))
                    .Select(static k => new DeletedObject { Key = k }),
            ],
            DeleteErrors =
            [
                .. keys.Where(static k => k.StartsWith("fail-", StringComparison.Ordinal))
                    .Select(k => new DeleteError
                    {
                        Key = k,
                        Code = errorCode,
                        Message = errorMessage,
                    }),
            ],
        };

        return response.DeleteErrors.Count > 0
            ? Task.FromException<DeleteObjectsResponse>(new DeleteObjectsException(response))
            : Task.FromResult(response);
    }

    private void _ArrangeMoveCopy()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.ArgAt<string>(1), "target.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(_NotFound())
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            );
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectMetadataResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    ContentLength = 16,
                    ETag = "\"source-etag\"",
                }
            );
        _s3.CopyObjectAsync(default!, AbortToken)
            .ReturnsForAnyArgs(new CopyObjectResponse { HttpStatusCode = HttpStatusCode.OK });
    }

    [Fact]
    public async Task upload_does_not_create_a_missing_bucket()
    {
        _s3.PutObjectAsync(default!, AbortToken)
            .ReturnsForAnyArgs(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("hello"u8.ToArray());
        await sut.UploadAsync(new BlobLocation("bucket", "file.txt"), stream, cancellationToken: AbortToken);

        await _s3.DidNotReceiveWithAnyArgs().PutBucketAsync(default(PutBucketRequest)!, AbortToken);
        await _s3.ReceivedWithAnyArgs(1).PutObjectAsync(default!, AbortToken);
    }

    [Fact]
    public async Task get_blob_info_and_download_strip_canonicalized_x_amz_meta_prefix_case_insensitively()
    {
        var expectedCreated = new DateTimeOffset(2026, 4, 5, 12, 0, 0, TimeSpan.Zero);
        var headResponse = new GetObjectMetadataResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            ContentLength = 5,
            LastModified = _UnspecifiedLastModified,
        };
        headResponse.Metadata["X-Amz-Meta-Author"] = "alice";
        headResponse.Metadata["X-Amz-Meta-Uploaddate"] = expectedCreated.ToString("O", CultureInfo.InvariantCulture);
        headResponse.Metadata["X-Amz-Meta-Extension"] = ".txt";

        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(headResponse);

        var getResponse = new GetObjectResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            ResponseStream = new MemoryStream("hello"u8.ToArray()),
        };
        getResponse.Headers.ContentLength = 5;
        getResponse.Metadata["X-Amz-Meta-Author"] = "alice";
        getResponse.Metadata["X-Amz-Meta-Uploaddate"] = expectedCreated.ToString("O", CultureInfo.InvariantCulture);
        getResponse.Metadata["X-Amz-Meta-Extension"] = ".txt";

        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>()).Returns(getResponse);

        var sut = _CreateSut();
        var location = new BlobLocation("bucket", "report.txt");

        var info = await sut.GetBlobInfoAsync(location, AbortToken);
        await using var download = await sut.OpenReadStreamAsync(location, AbortToken);

        info.Should().NotBeNull();
        info!.Created.Should().Be(expectedCreated);
        info.Metadata.Should()
            .Equal(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Author"] = "alice" });

        download.Should().NotBeNull();
        download!
            .Metadata.Should()
            .Equal(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Author"] = "alice" });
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

        captured.Should().NotBeNull();
        captured!.BucketName.Should().Be("my-bucket");
        captured.Key.Should().Be("Reports/Q1.pdf");
    }

    [Theory]
    [InlineData("q1", "application/json", "application/json")]
    [InlineData("q1.pdf", null, "application/pdf")]
    public async Task upload_resolves_content_type_from_explicit_value_or_key_extension(
        string fileName,
        string? explicitContentType,
        string expectedContentType
    )
    {
        PutObjectRequest? captured = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

        var sut = _CreateSut();

        await using var stream = new MemoryStream("{}"u8.ToArray());
        await sut.UploadAsync(
            new BlobLocation("bucket", "reports", fileName),
            stream,
            contentType: explicitContentType,
            cancellationToken: AbortToken
        );

        captured.Should().NotBeNull();
        captured!.ContentType.Should().Be(expectedContentType);
    }

    [Fact]
    public async Task bulk_upload_returns_results_aligned_to_input_blob_order_under_failures()
    {
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var key = ci.Arg<PutObjectRequest>().Key;

                return key.StartsWith("fail-", StringComparison.Ordinal)
                    ? Task.FromException<PutObjectResponse>(new AmazonS3Exception(key))
                    : Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });
            });

        var sut = _CreateSut();
        List<BlobUploadRequest> blobs =
        [
            .. Enumerable
                .Range(0, 50)
                .Select(i => new BlobUploadRequest(
                    $"{(i % 2 == 0 ? "fail" : "ok")}-{i:000}.txt",
                    new MemoryStream("x"u8.ToArray())
                )),
        ];

        var results = await sut.BulkUploadAsync("bucket", blobs, AbortToken);

        results.Should().HaveCount(blobs.Count);

        for (var i = 0; i < blobs.Count; i++)
        {
            var expectedFailure = i % 2 == 0;

            results[i]
                .IsFailed.Should()
                .Be(expectedFailure, "result at index {0} must describe blobs[{0}] ({1})", i, blobs[i].Path);
            results[i].Path.Should().Be(blobs[i].Path);

            if (expectedFailure)
            {
                results[i].Exception!.Message.Should().Be(blobs[i].Path);
            }
        }
    }

    [Fact]
    public async Task bulk_upload_propagates_cancellation()
    {
        using var cts = new CancellationTokenSource();

        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();

                return await Task.FromException<PutObjectResponse>(new OperationCanceledException(cts.Token));
            });

        var sut = _CreateSut();
        IReadOnlyCollection<BlobUploadRequest> blobs = [new("cancel.txt", new MemoryStream("x"u8.ToArray()))];

        var act = () => sut.BulkUploadAsync("bucket", blobs, cts.Token).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task bulk_upload_records_backend_timeout_cancellation_as_that_items_failure(bool useDefaultToken)
    {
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

        var results = await sut.BulkUploadAsync("bucket", blobs, useDefaultToken ? CancellationToken.None : cts.Token);

        results.Should().HaveCount(2);
        results[0].Path.Should().Be("timeout.txt");
        results[0].IsFailed.Should().BeTrue();
        results[0].Exception.Should().BeOfType<TaskCanceledException>();
        results[1].Path.Should().Be("ok.txt");
        results[1].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
    }

    [Fact]
    public async Task bulk_delete_uses_s3_batch_delete_and_maps_delete_errors()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.ArgAt<string>(1), "absent.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(_NotFound())
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            );

        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var keys = ci.Arg<DeleteObjectsRequest>().Objects.ConvertAll(static item => item.Key);
                var response = new DeleteObjectsResponse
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

                return Task.FromException<DeleteObjectsResponse>(new DeleteObjectsException(response));
            });

        var sut = _CreateSut();

        var results = await sut.BulkDeleteAsync(
            "bucket",
            ["ok.txt", "fail.txt", "absent.txt", "../escape.txt"],
            AbortToken
        );

        results.Should().HaveCount(4);
        results[0].Path.Should().Be("ok.txt");
        results[0].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
        results[1].Path.Should().Be("fail.txt");
        results[1].IsFailed.Should().BeTrue();
        results[2].Path.Should().Be("absent.txt");
        results[2].Outcome.Should().Be(BlobBulkOutcome.NotFound);
        results[3].Path.Should().Be("../escape.txt");
        results[3].Location.Should().BeNull();
        results[3].IsFailed.Should().BeTrue();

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
        using var cts = new CancellationTokenSource();

        _s3.GetObjectMetadataAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();

                return await Task.FromException<DeleteObjectsResponse>(new OperationCanceledException(cts.Token));
            });

        var sut = _CreateSut();

        var act = () => sut.BulkDeleteAsync("bucket", ["cancel.txt"], cts.Token).AsTask();

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task bulk_delete_records_backend_timeout_cancellation_on_head_as_that_items_failure(
        bool useDefaultToken
    )
    {
        _s3.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.ArgAt<string>(1), "timeout.txt", StringComparison.Ordinal)
                    ? Task.FromException<GetObjectMetadataResponse>(new TaskCanceledException("head timeout"))
                    : Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            );
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(
                    new DeleteObjectsResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK,
                        DeletedObjects = [new DeletedObject { Key = "ok.txt" }],
                    }
                )
            );

        var sut = _CreateSut();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        var results = await sut.BulkDeleteAsync("bucket", ["timeout.txt", "ok.txt"], token);

        results.Should().HaveCount(2);
        results[0].Path.Should().Be("timeout.txt");
        results[0].IsFailed.Should().BeTrue();
        results[0].Exception.Should().BeOfType<TaskCanceledException>();
        results[1].Path.Should().Be("ok.txt");
        results[1].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task bulk_delete_records_backend_timeout_cancellation_on_delete_chunk_as_chunk_failure(
        bool useDefaultToken
    )
    {
        _s3.GetObjectMetadataAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });

        var deleteCalls = 0;
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (++deleteCalls == 1)
                {
                    return Task.FromException<DeleteObjectsResponse>(new TaskCanceledException("batch timeout"));
                }

                var keys = ci.Arg<DeleteObjectsRequest>().Objects.ConvertAll(static item => item.Key);
                return Task.FromResult(
                    new DeleteObjectsResponse
                    {
                        HttpStatusCode = HttpStatusCode.OK,
                        DeletedObjects = keys.ConvertAll(static key => new DeletedObject { Key = key }),
                    }
                );
            });

        var paths = Enumerable.Range(0, 1001).Select(static i => $"item-{i:D4}.txt").ToArray();
        var sut = _CreateSut();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        var results = await sut.BulkDeleteAsync("bucket", paths, token);

        deleteCalls.Should().Be(2);
        results.Should().HaveCount(1001);
        results.Take(1000).Should().AllSatisfy(r => r.Exception.Should().BeOfType<TaskCanceledException>());
        results[1000].Outcome.Should().Be(BlobBulkOutcome.Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task delete_all_records_backend_timeout_cancellation_and_continues_remaining_pages(
        bool useDefaultToken
    )
    {
        var listCalls = 0;
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++listCalls == 1
                    ? Task.FromResult(
                        new ListObjectsV2Response
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            IsTruncated = true,
                            NextContinuationToken = "page-2",
                            S3Objects = [new S3Object { Key = "a.txt" }],
                        }
                    )
                    : Task.FromResult(
                        new ListObjectsV2Response
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            IsTruncated = false,
                            S3Objects = [new S3Object { Key = "b.txt" }],
                        }
                    )
            );

        var deleteCalls = 0;
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                ++deleteCalls == 1
                    ? Task.FromException<DeleteObjectsResponse>(new TaskCanceledException("delete timeout"))
                    : Task.FromResult(
                        new DeleteObjectsResponse
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            DeletedObjects = ci.Arg<DeleteObjectsRequest>()
                                .Objects.ConvertAll(static item => new DeletedObject { Key = item.Key }),
                        }
                    )
            );

        var sut = _CreateSut();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 1), token).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion.Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<TaskCanceledException>();
        deleteCalls.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task delete_all_records_backend_timeout_cancellation_on_retry_and_continues_remaining_pages(
        bool useDefaultToken
    )
    {
        var listCalls = 0;
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++listCalls == 1
                    ? Task.FromResult(
                        new ListObjectsV2Response
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            IsTruncated = true,
                            NextContinuationToken = "page-2",
                            S3Objects = [new S3Object { Key = "fail-0" }],
                        }
                    )
                    : Task.FromResult(
                        new ListObjectsV2Response
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            IsTruncated = false,
                            S3Objects = [new S3Object { Key = "ok-1" }],
                        }
                    )
            );

        var deleteCalls = 0;
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                deleteCalls++;

                return deleteCalls switch
                {
                    1 => _BuildDeleteResult(ci.Arg<DeleteObjectsRequest>(), "InternalError", "transient"),
                    2 => Task.FromException<DeleteObjectsResponse>(new TaskCanceledException("retry timeout")),
                    _ => Task.FromResult(
                        new DeleteObjectsResponse
                        {
                            HttpStatusCode = HttpStatusCode.OK,
                            DeletedObjects = [new DeletedObject { Key = "ok-1" }],
                        }
                    ),
                };
            });

        var sut = _CreateSut();
        var token = useDefaultToken ? CancellationToken.None : AbortToken;

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket", pageSize: 1), token).AsTask();

        var assertion = await act.Should().ThrowAsync<AggregateException>();
        assertion.Which.InnerExceptions.Should().ContainSingle();
        assertion.Which.InnerExceptions[0].Message.Should().Contain("fail-0");
        deleteCalls.Should().Be(3);
    }

    [Fact]
    public async Task delete_all_counts_objects_deleted_on_the_partial_failure_retry()
    {
        _ArrangeListKeys("ok-0", "ok-1", "ok-2", "fail-0", "fail-1");
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                _BuildDeleteResult(
                    ci.Arg<DeleteObjectsRequest>(),
                    "InternalError",
                    "transient",
                    succeedOnRetryOnly: true
                )
            );

        var sut = _CreateSut();

        var deleted = await sut.DeleteAllAsync(new BlobQuery("bucket"), AbortToken);

        deleted.Should().Be(5);
        await _s3.ReceivedWithAnyArgs(2).DeleteObjectsAsync(default!, AbortToken);
    }

    [Fact]
    public async Task delete_all_throws_when_retry_still_reports_failures()
    {
        _ArrangeListKeys("ok-0", "fail-0", "fail-1");
        _s3.DeleteObjectsAsync(Arg.Any<DeleteObjectsRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => _BuildDeleteResult(ci.Arg<DeleteObjectsRequest>(), "AccessDenied", "persistent"));

        var sut = _CreateSut();

        var act = () => sut.DeleteAllAsync(new BlobQuery("bucket"), AbortToken).AsTask();

        var assertion = await act.Should()
            .ThrowAsync<AggregateException>()
            .WithMessage("DeleteAllAsync failed with 2 failure(s).*");
        assertion.Which.InnerExceptions.Should().HaveCount(2);
        assertion.Which.InnerExceptions.Select(static e => e.Message).Should().Contain(m => m.Contains("fail-0"));
        assertion.Which.InnerExceptions.Select(static e => e.Message).Should().Contain(m => m.Contains("fail-1"));
        await _s3.ReceivedWithAnyArgs(2).DeleteObjectsAsync(default!, AbortToken);
    }

    [Fact]
    public async Task move_rejects_occupied_destination_without_copying_or_deleting()
    {
        _s3.GetObjectMetadataAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });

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
        _ArrangeMoveCopy();
        var deleteError = new AmazonS3Exception("delete failed");
        _s3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                string.Equals(ci.Arg<DeleteObjectRequest>().Key, "source.txt", StringComparison.Ordinal)
                    ? Task.FromException<DeleteObjectResponse>(deleteError)
                    : Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.OK })
            );

        var sut = _CreateSut();

        var act = () =>
            sut.MoveAsync(
                    new BlobLocation("bucket", "source.txt"),
                    new BlobLocation("bucket", "target.txt"),
                    AbortToken
                )
                .AsTask();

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
        _ArrangeMoveCopy();
        _s3.DeleteObjectAsync(default!, AbortToken)
            .ReturnsForAnyArgs(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.InternalServerError });

        var sut = _CreateSut();

        var moved = await sut.MoveAsync(
            new BlobLocation("bucket", "source.txt"),
            new BlobLocation("bucket", "target.txt"),
            AbortToken
        );

        moved.Should().BeTrue();
        await _s3.ReceivedWithAnyArgs(1).DeleteObjectAsync(default!, AbortToken);
        await _s3.Received(1)
            .DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.BucketName == "bucket" && request.Key == "source.txt"),
                Arg.Any<CancellationToken>()
            );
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
            .ThrowsAsync(_NotFound("no such bucket"));

        (await _CreateSut().ExistsAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task get_blob_info_returns_null_when_bucket_missing()
    {
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(_NotFound("no such bucket"));

        (await _CreateSut().GetBlobInfoAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task get_blob_info_converts_unspecified_last_modified_to_utc()
    {
        // AWS SDK returns S3 Last-Modified with DateTimeKind.Unspecified; it must be treated as UTC, not local.
        _s3.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new GetObjectMetadataResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    LastModified = _UnspecifiedLastModified,
                }
            );

        var info = await _CreateSut().GetBlobInfoAsync(new BlobLocation("bucket", "file.txt"), AbortToken);

        info.Should().NotBeNull();
        info!.Modified.Offset.Should().Be(TimeSpan.Zero);
        info.Modified.UtcDateTime.Should().Be(DateTime.SpecifyKind(_UnspecifiedLastModified, DateTimeKind.Utc));
    }

    [Fact]
    public async Task list_converts_unspecified_last_modified_to_utc()
    {
        _s3.ListObjectsV2Async(default!, AbortToken)
            .ReturnsForAnyArgs(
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
                            LastModified = _UnspecifiedLastModified,
                        },
                    ],
                }
            );

        var page = await _CreateSut().ListAsync(new BlobQuery("bucket"), AbortToken);

        page.Items.Should().ContainSingle();
        page.Items[0].Modified.Offset.Should().Be(TimeSpan.Zero);
        page.Items[0]
            .Modified.UtcDateTime.Should()
            .Be(DateTime.SpecifyKind(_UnspecifiedLastModified, DateTimeKind.Utc));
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
        _s3.GetObjectAsync(default!, AbortToken).ReturnsForAnyArgs(response);

        await using var result = await _CreateSut()
            .OpenReadStreamAsync(new BlobLocation("bucket", "file.txt"), AbortToken);

        result.Should().NotBeNull();
        result.ContentLength.Should().Be(5);
        result.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public async Task open_read_stream_returns_null_when_bucket_missing()
    {
        _s3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(_NotFound("no such bucket"));

        (await _CreateSut().OpenReadStreamAsync(new BlobLocation("missing", "file.txt"), AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task presigned_download_throws_on_non_positive_expiry()
    {
        var act = () =>
            _CreateSut()
                .GetPresignedDownloadUrlAsync(
                    new BlobLocation("bucket", "file.txt"),
                    TimeSpan.Zero,
                    cancellationToken: AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void implements_presigned_url_capability_with_content_type_upload_constraint()
    {
        var sut = _CreateSut();

        sut.Should().BeAssignableTo<IPresignedUrlBlobStorage>();
        sut.SupportedUploadConstraints.Should().Be(PresignedUploadConstraintKinds.ContentType);
    }

    [Fact]
    public async Task presigned_download_url_uses_get_verb_for_the_blob()
    {
        var location = new BlobLocation("bucket", "file.txt");
        var expiry = TimeSpan.FromMinutes(15);
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-get");

        var url = await _CreateSut().GetPresignedDownloadUrlAsync(location, expiry, cancellationToken: AbortToken);

        url.Should().Be(new Uri("https://example.com/signed-get"));
        await _s3.Received(1)
            .GetPreSignedURLAsync(
                Arg.Is<GetPreSignedUrlRequest>(r =>
                    r.Verb == HttpVerb.GET && r.BucketName == "bucket" && r.Key == "file.txt"
                )
            );

        // The SDK owns the clock behind Expires, so the lifetime is read from a URL it really signed. It can only shrink,
        // by the time that passes between computing Expires and signing.
        await using var signingSut = _CreateSigningSut();
        var signedUrl = await signingSut.GetPresignedDownloadUrlAsync(location, expiry, cancellationToken: AbortToken);
        var lifetime = long.Parse(
            HttpUtility.ParseQueryString(signedUrl.Query)["X-Amz-Expires"]!,
            CultureInfo.InvariantCulture
        );
        lifetime.Should().BeInRange((long)expiry.TotalSeconds - 5, (long)expiry.TotalSeconds);
    }

    [Theory]
    [InlineData("file.txt", null, null)]
    [InlineData("report.pdf", "application/pdf", null)]
    [InlineData("report.pdf", "application/pdf", 1024L)]
    public async Task presigned_upload_url_uses_put_verb_and_applies_supported_constraints(
        string blobName,
        string? contentType,
        long? maxLength
    )
    {
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://example.com/signed-put");
        var constraints =
            contentType is null && maxLength is null
                ? null
                : new PresignedUploadConstraints { ContentType = contentType, MaxLength = maxLength };

        var url = await _CreateSut()
            .GetPresignedUploadUrlAsync(
                new BlobLocation("bucket", blobName),
                TimeSpan.FromMinutes(15),
                constraints,
                AbortToken
            );

        url.Should().Be(new Uri("https://example.com/signed-put"));
        await _s3.Received(1)
            .GetPreSignedURLAsync(
                Arg.Is<GetPreSignedUrlRequest>(r =>
                    r.Verb == HttpVerb.PUT && r.Key == blobName && r.ContentType == contentType
                )
            );
    }

    [Fact]
    public async Task presigned_upload_url_includes_content_type_in_the_signed_headers()
    {
        await using var sut = _CreateSigningSut();

        var url = await sut.GetPresignedUploadUrlAsync(
            new BlobLocation("bucket", "report.pdf"),
            TimeSpan.FromMinutes(15),
            new PresignedUploadConstraints { ContentType = "application/pdf" },
            AbortToken
        );

        var signedHeaders = HttpUtility.ParseQueryString(url.Query)["X-Amz-SignedHeaders"];
        signedHeaders.Should().NotBeNull();
        signedHeaders!.Split(';').Should().Contain("content-type");
    }

    [Fact]
    public async Task presigned_download_url_signs_the_response_header_overrides()
    {
        await using var sut = _CreateSigningSut();
        const string fileName = "تقرير مارس.pdf";

        var url = await sut.GetPresignedDownloadUrlAsync(
            new BlobLocation("bucket", "report.bin"),
            TimeSpan.FromMinutes(15),
            new PresignedDownloadOptions { FileName = fileName, ContentType = "application/pdf" },
            AbortToken
        );

        var query = HttpUtility.ParseQueryString(url.Query);
        query["response-content-type"].Should().Be("application/pdf");
        var disposition = query["response-content-disposition"];
        disposition.Should().Be(BlobStorageHelpers.BuildAttachmentContentDisposition(fileName));
        ContentDispositionHeaderValue.Parse(disposition!).FileNameStar.Should().Be(fileName);
    }

    [Fact]
    public async Task presigned_download_url_carries_no_overrides_when_the_options_are_empty()
    {
        await using var sut = _CreateSigningSut();
        var location = new BlobLocation("bucket", "report.pdf");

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

        var keys = HttpUtility.ParseQueryString(withoutOptions.Query).AllKeys;
        keys.Should().NotContain(key => key!.StartsWith("response-", StringComparison.Ordinal));
        HttpUtility.ParseQueryString(withEmptyOptions.Query).AllKeys.Should().BeEquivalentTo(keys);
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

    [Theory]
    [InlineData(2000)]
    [InlineData(2099)]
    public async Task presigned_expiry_matches_the_signed_url_when_time_provider_is_skewed(int fakeYear)
    {
        // given
        var fakeTimeProvider = new FakeTimeProvider(new DateTimeOffset(fakeYear, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var sut = _CreateSigningSut(fakeTimeProvider, authenticationRegion: "eu-central-1");
        var location = new BlobLocation("bucket", "report.pdf");
        var expiry = TimeSpan.FromMinutes(15);

        // when
        var download = await sut.GetPresignedDownloadUrlWithExpiryAsync(
            location,
            expiry,
            new PresignedDownloadOptions { FileName = "invoice.pdf" },
            AbortToken
        );
        var upload = await sut.GetPresignedUploadUrlWithExpiryAsync(
            location,
            expiry,
            new PresignedUploadConstraints { ContentType = "application/pdf" },
            AbortToken
        );

        // then
        HttpUtility
            .ParseQueryString(download.Url.Query)["response-content-disposition"]
            .Should()
            .Contain("invoice.pdf");
        HttpUtility.ParseQueryString(upload.Url.Query)["X-Amz-SignedHeaders"].Should().Contain("content-type");

        foreach (var presigned in new[] { download, upload })
        {
            var query = HttpUtility.ParseQueryString(presigned.Url.Query);
            var signedAt = DateTimeOffset.ParseExact(
                query["X-Amz-Date"]!,
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
            );
            var lifetime = long.Parse(query["X-Amz-Expires"]!, CultureInfo.InvariantCulture);
            presigned.ExpiresAt.Should().Be(signedAt.AddSeconds(lifetime));
            presigned.ExpiresAt.Offset.Should().Be(TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task presigned_expiry_matches_the_signed_url_when_the_sdk_falls_back_to_signature_v2()
    {
        // given: SigV4 caps a URL at 7 days, so the SDK signs a longer one with SigV2 where the region allows it.
        await using var sut = _CreateSigningSut(authenticationRegion: "us-east-1");

        // when
        var presigned = await sut.GetPresignedDownloadUrlWithExpiryAsync(
            new BlobLocation("bucket", "report.pdf"),
            TimeSpan.FromDays(8),
            cancellationToken: AbortToken
        );

        // then
        var query = HttpUtility.ParseQueryString(presigned.Url.Query);
        query.AllKeys.Should().NotContain("X-Amz-Date");
        var expires = long.Parse(query["Expires"]!, CultureInfo.InvariantCulture);
        presigned.ExpiresAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?X-Amz-Expires=900")]
    [InlineData("?X-Amz-Date=20260101T000000Z")]
    [InlineData("?X-Amz-Date=yesterday&X-Amz-Expires=900")]
    [InlineData("?X-Amz-Date=20260101T000000Z&X-Amz-Expires=-900")]
    [InlineData("?X-Amz-Date=20260101T000000Z&X-Amz-Expires=9223372036854775807")]
    [InlineData("?X-Amz-Date=20260101T000000Z&X-Amz-Expires=251635075200")]
    [InlineData("?Expires=1766424000000")]
    public async Task presigned_expiry_throws_without_the_url_when_the_client_signs_no_readable_expiry(string query)
    {
        // given
        var signedUrl = "https://example.com/signed-url" + query;
        _s3.GetPreSignedURLAsync(Arg.Any<GetPreSignedUrlRequest>()).Returns(signedUrl);
        var sut = _CreateSut();
        var location = new BlobLocation("bucket", "report.pdf");
        var expiry = TimeSpan.FromMinutes(15);

        // when
        var url = await sut.GetPresignedDownloadUrlAsync(location, expiry, cancellationToken: AbortToken);
        var withExpiry = () =>
            sut.GetPresignedDownloadUrlWithExpiryAsync(location, expiry, cancellationToken: AbortToken).AsTask();

        // then
        url.Should().Be(new Uri(signedUrl));
        var exception = (await withExpiry.Should().ThrowAsync<InvalidOperationException>()).Which;
        exception.Message.Should().NotContain("example.com");
    }
}
