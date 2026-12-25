// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Headless.Tus.Models;
using Microsoft.AspNetCore.Http;
using Tests.TestSetup;
using tusdotnet.Interfaces;

namespace Tests.Concurrency;

/// <summary>
/// The write that creates an upload's blob. It must not replace an upload that appeared after the creation began, and
/// it must create the upload once when the connection breaks and the SDK sends it twice.
/// </summary>
[Collection<TusAzureFixture>]
public sealed class CreationWriteTests(TusAzureFixture fixture) : TestBase
{
    private const int _Length = 300;

    private readonly HttpContextAccessor _accessor = new();
    private readonly BlobWriteGate _writes = new(RequestMethod.Put, comp: null);
    private readonly BreakableConnection _connection = new();

    private readonly TusAzureStoreOptions _options = new()
    {
        ContainerName = "tuscreationwrites",
        BlobPrefix = $"{Guid.NewGuid():N}/",
        DeletePartialFilesOnConcat = true,
    };

    private BlobServiceClient _client = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var clientOptions = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04);
        clientOptions.AddPolicy(_writes, HttpPipelinePosition.PerCall);
        clientOptions.Transport = new HttpClientTransport(_connection);
        _client = new BlobServiceClient(fixture.Container.GetConnectionString(), clientOptions);
        await new TusAzureContainerProvisioner(_client, _options).ProvisionAsync(AbortToken);
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _accessor.HttpContext = null;
        _writes.Dispose();
        _connection.Dispose();

        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("partial")]
    [InlineData("final")]
    public async Task should_refuse_a_creation_when_an_upload_with_its_id_appeared_meanwhile(string newUpload)
    {
        // given - an id provider that repeats an id, and a creation held at its first write
        const int otherLength = 700;
        var partialId = await _CreateFinishedPartialAsync(Faker.Random.Bytes(_Length));
        var fileId = Guid.NewGuid().ToString("N");
        var store = _CreateStore(new FixedFileIdProvider(fileId));
        _writes.Arm(fileId);
        var creation = _CreateAsync(store, newUpload, partialId);
        await _writes.WaitForArrivalAsync(AbortToken);
        _writes.Disarm();

        // when - another creation with the id gets there first
        await store.CreateFileAsync(otherLength, metadata: null, AbortToken);
        _writes.ReleaseOne();
        var act = async () => await creation;

        // then - the held one fails, and the upload that was there first stays as it was
        (await act.Should().ThrowAsync<RequestFailedException>()).Which.Status.Should().Be(409);
        (await store.GetUploadLengthAsync(fileId, AbortToken)).Should().Be(otherLength);
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(0);
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("partial")]
    [InlineData("final")]
    public async Task should_create_an_upload_when_the_answer_to_its_write_was_lost(string newUpload)
    {
        // given - a connection that breaks once the write landed, so the SDK sends it again
        var content = Faker.Random.Bytes(_Length);
        var partialId = await _CreateFinishedPartialAsync(content);
        var store = _CreateStore();
        _connection.LoseNextAnswer(_IsCreatingWrite);

        // when - the request that creates the upload also writes its content, or deletes its partial
        _accessor.HttpContext = new DefaultHttpContext();
        var fileId = await _CreateAsync(store, newUpload, partialId);

        if (newUpload is not "final")
        {
            await _AppendAsync(store, fileId, content);
        }

        // then
        _connection.HasBroken.Should().BeTrue();
        var (stored, metadata) = await _ReadAsync(fileId);
        stored.Should().Equal(content);
        metadata.DeletesPartials.Should().BeFalse();
        (await store.FileExistAsync(partialId, AbortToken)).Should().Be(newUpload is not "final");
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("partial")]
    [InlineData("final")]
    public async Task should_keep_an_upload_when_the_first_send_of_its_creation_arrives_late(string newUpload)
    {
        // given - an upload the second send created, with its content
        var content = Faker.Random.Bytes(_Length);
        var partialId = await _CreateFinishedPartialAsync(content);
        var store = _CreateStore();
        _connection.DelayNext(_IsCreatingWrite);
        var fileId = await _CreateAsync(store, newUpload, partialId);

        if (newUpload is not "final")
        {
            await _AppendAsync(store, fileId, content);
        }

        // when
        var answer = await _connection.DeliverLateAsync(AbortToken);

        // then
        answer.Should().Be(HttpStatusCode.Conflict);
        var (stored, metadata) = await _ReadAsync(fileId);
        stored.Should().Equal(content);
        metadata.DeletesPartials.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_creation_when_the_answer_to_its_write_was_lost_and_the_application_chose_its_id()
    {
        // given
        var store = _CreateStore(new FixedFileIdProvider(Guid.NewGuid().ToString("N")));
        _connection.LoseNextAnswer(_IsCreatingWrite);

        // when
        var act = () => store.CreateFileAsync(_Length, metadata: null, AbortToken);

        // then - the blob it finds may be another upload's, so the client has to create a new one
        (await act.Should().ThrowAsync<RequestFailedException>()).Which.Status.Should().Be(409);
        _connection.HasBroken.Should().BeTrue();
    }

    // Put Blob creates a regular or a partial upload, and Put Block List a final one. Put Block only stages a block.
    private static bool _IsCreatingWrite(HttpRequestMessage request)
    {
        var query = request.RequestUri!.Query;

        return request.Method == HttpMethod.Put
            && (
                !query.Contains("comp=", StringComparison.Ordinal)
                || query.Contains("comp=blocklist", StringComparison.Ordinal)
            );
    }

    private TusAzureStore _CreateStore(ITusFileIdProvider? fileIdProvider = null)
    {
        return new TusAzureStore(
            _client,
            _options,
            fileIdProvider: fileIdProvider,
            loggerFactory: LoggerFactory,
            httpContextAccessor: _accessor
        );
    }

    private static Task<string> _CreateAsync(TusAzureStore store, string newUpload, string partialId)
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

    private static async Task _AppendAsync(TusAzureStore store, string fileId, byte[] content)
    {
        await using var stream = new MemoryStream(content, writable: false);
        await store.AppendDataAsync(fileId, stream, AbortToken);
    }

    private async Task<(byte[] Content, TusAzureMetadata Metadata)> _ReadAsync(string fileId)
    {
        BlobDownloadResult blob = await _client
            .GetBlobContainerClient(_options.ContainerName)
            .GetBlobClient(_options.BlobPrefix + fileId)
            .DownloadContentAsync(AbortToken);

        return (blob.Content.ToArray(), TusAzureMetadata.FromAzure(blob.Details.Metadata));
    }
}
