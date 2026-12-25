// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;

namespace Tests.S3;

public sealed class TusS3StateStoreTests : TestBase
{
    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed, "PreconditionFailed", true)]
    [InlineData(HttpStatusCode.Conflict, "ConditionalRequestConflict", true)]
    [InlineData(HttpStatusCode.Conflict, "OperationAborted", false)]
    [InlineData(HttpStatusCode.NotFound, "NoSuchKey", true)]
    [InlineData(HttpStatusCode.NotFound, "NoSuchBucket", false)]
    [InlineData(HttpStatusCode.InternalServerError, "InternalError", false)]
    public void should_tell_a_stale_write_from_other_failures(HttpStatusCode status, string errorCode, bool stale)
    {
        // given
        var exception = InMemoryS3.Error(status, errorCode);

        // when
        var result = TusS3StateStore.IsStaleWrite(exception);

        // then - a missing bucket or an aborted operation is a fault to surface, not a lost race to absorb
        result.Should().Be(stale);
    }

    [Fact]
    public async Task should_report_the_refusal_when_a_creation_is_refused_and_no_state_is_there_yet()
    {
        // given - the first send of the creation is still being stored, so storage refuses the second one
        var refusal = InMemoryS3.Error(HttpStatusCode.Conflict, "ConditionalRequestConflict");
        var s3 = new InMemoryS3 { FailPut = _ => refusal };
        var options = new TusS3StoreOptions { Bucket = "bucket", Prefix = "uploads/" };
        var store = new TusS3StateStore(s3.Client, options, new TusRequestMemo<TusS3LoadedUpload>(null), Logger);
        var state = new TusS3UploadState { PartSize = options.PartSize, UploadLength = 100 };

        // when
        var act = () => store.CreateAsync(new TusS3Keys("uploads/"), "upload-1", state, isOwnId: true, AbortToken);

        // then - the client gets an error it retries instead of an upload nobody has seen in storage
        (await act.Should().ThrowAsync<AmazonS3Exception>()).Which.Should().BeSameAs(refusal);
        s3.Requests.Should().Equal("PutObject", "GetObject");
    }

    [Fact]
    public async Task should_report_the_refusal_when_the_cleanup_claimed_the_upload_before_its_creation_was_sent_again()
    {
        // given - the first send landed without an answer, then the upload expired and the cleanup claimed it
        var s3 = new InMemoryS3();
        var options = new TusS3StoreOptions { Bucket = "bucket", Prefix = "uploads/" };
        var store = new TusS3StateStore(s3.Client, options, new TusRequestMemo<TusS3LoadedUpload>(null), Logger);
        var keys = new TusS3Keys("uploads/");
        var landed = await store.CreateAsync(keys, "upload-1", newState(), isOwnId: true, AbortToken);
        landed.State!.Status = TusS3UploadStatus.Gone;
        await store.UpdateAsync(keys, "upload-1", landed, AbortToken);

        // when
        var act = () => store.CreateAsync(keys, "upload-1", newState(), isOwnId: true, AbortToken);

        // then - going on would report an upload as created that the cleanup is about to delete
        (await act.Should().ThrowAsync<AmazonS3Exception>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.PreconditionFailed);

        TusS3UploadState newState() => new() { PartSize = options.PartSize, UploadLength = 100 };
    }
}
