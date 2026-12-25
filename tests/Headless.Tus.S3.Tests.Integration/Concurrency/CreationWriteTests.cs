// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Amazon.S3;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Tests.TestSetup;
using tusdotnet.Interfaces;

namespace Tests.Concurrency;

/// <summary>
/// The write of the state object that creates an upload. It must create the upload once when the connection breaks and
/// the SDK sends it twice.
/// </summary>
public abstract class CreationWriteTestsBase(IS3TestBackend backend) : TestBase
{
    private const int _Length = 300;

    private readonly HttpContextAccessor _accessor = new();
    private readonly S3TestClient _client = backend.CreateClient();

    private readonly TusS3StoreOptions _options = new()
    {
        Bucket = backend.Bucket,
        Prefix = $"creation-{Guid.NewGuid():N}/",
    };

    private TusS3RawObjects _raw = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _options.Provider = _client.Provider;
        await backend.EnsureBucketExistsAsync(AbortToken);
        await new TusS3BucketProvisioner(_client.S3, _options, LoggerFactory).ProvisionAsync(AbortToken);
        _raw = new TusS3RawObjects(_client, _options);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _accessor.HttpContext = null;
        _client.Dispose();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("partial")]
    [InlineData("final")]
    public virtual async Task should_create_an_upload_when_the_answer_to_its_write_was_lost(string newUpload)
    {
        // given - a connection that breaks once the write landed, so the SDK sends it again
        var content = Faker.Random.Bytes(_Length);
        var partialId = await _CreateFinishedPartialAsync(content);
        var store = _CreateStore();
        _client.Connection.LoseNextAnswer(_IsStateWrite);

        // when - the request that creates the upload also writes its content
        _accessor.HttpContext = new DefaultHttpContext();
        var fileId = await _CreateAsync(store, newUpload, partialId);

        if (newUpload is not "final")
        {
            await _AppendAsync(store, fileId, content);
        }

        // then
        _client.Connection.HasBroken.Should().BeTrue();
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
        (await _raw.ReadStateAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("partial")]
    public virtual async Task should_keep_an_upload_in_progress_when_the_first_send_of_its_creation_arrives_late(
        string newUpload
    )
    {
        // given - an upload the second send created, with a part of its content
        const int received = 100;
        var content = Faker.Random.Bytes(_Length);
        var store = _CreateStore();
        _client.Connection.DelayNext(_IsStateWrite);
        var fileId = await _CreateAsync(store, newUpload, partialId: "");
        await _AppendAsync(store, fileId, content[..received]);

        // when
        var answer = await _client.Connection.DeliverLateAsync(AbortToken);

        // then - the client goes on from where it was
        answer.Should().Be(HttpStatusCode.PreconditionFailed);
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(received);
        await _AppendAsync(store, fileId, content[received..]);
        (await _raw.ReadFinishedObjectAsync(fileId, AbortToken)).Should().Equal(content);
    }

    [Fact]
    public virtual async Task should_refuse_a_creation_when_the_answer_to_its_write_was_lost_and_the_application_chose_its_id()
    {
        // given
        var store = _CreateStore(new FixedFileIdProvider(Guid.NewGuid().ToString("N")));
        _client.Connection.LoseNextAnswer(_IsStateWrite);

        // when
        var act = () => store.CreateFileAsync(_Length, metadata: null, AbortToken);

        // then - the state it finds may be another upload's, so the client has to create a new one
        (await act.Should().ThrowAsync<AmazonS3Exception>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.PreconditionFailed);
        _client.Connection.HasBroken.Should().BeTrue();
    }

    private static bool _IsStateWrite(HttpRequestMessage request)
    {
        return S3Operation.Of(request) is S3Operation.PutObject
            && request.RequestUri!.AbsolutePath.EndsWith("/info", StringComparison.Ordinal);
    }

    private TusS3Store _CreateStore(ITusFileIdProvider? fileIdProvider = null)
    {
        return new TusS3Store(
            _client.S3,
            _options,
            fileIdProvider: fileIdProvider,
            loggerFactory: LoggerFactory,
            httpContextAccessor: _accessor
        );
    }

    private static Task<string> _CreateAsync(TusS3Store store, string newUpload, string partialId)
    {
        return newUpload switch
        {
            "partial" => store.CreatePartialFileAsync(_Length, metadata: null, AbortToken),
            "final" => store.CreateFinalFileAsync([partialId], metadata: null, AbortToken),
            _ => store.CreateFileAsync(_Length, metadata: null, AbortToken),
        };
    }

    private async Task<string> _CreateFinishedPartialAsync(byte[] content)
    {
        var store = _CreateStore();
        var partialId = await store.CreatePartialFileAsync(content.Length, metadata: null, AbortToken);
        await _AppendAsync(store, partialId, content);

        return partialId;
    }

    private static async Task _AppendAsync(TusS3Store store, string fileId, byte[] content)
    {
        await using var stream = new MemoryStream(content, writable: false);
        await store.AppendDataAsync(fileId, stream, AbortToken);
    }
}

[Collection<TusS3RustFsFixture>]
public sealed class RustFsCreationWriteTests(TusS3RustFsFixture fixture) : CreationWriteTestsBase(fixture);

[Collection<TusS3LocalStackFixture>]
public sealed class LocalStackCreationWriteTests(TusS3LocalStackFixture fixture) : CreationWriteTestsBase(fixture);

// Cloudflare R2 through a client whose connection breaks; skips without R2 credentials.
[Collection<TusS3R2Fixture>]
public sealed class R2CreationWriteTests(TusS3R2Fixture fixture) : CreationWriteTestsBase(fixture);
