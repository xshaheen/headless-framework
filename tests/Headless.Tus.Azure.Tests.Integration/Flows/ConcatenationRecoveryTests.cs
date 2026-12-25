// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Tests.TestSetup;
using tusdotnet.Interfaces;
using TusAzureMetadata = Headless.Tus.Models.TusAzureMetadata;

namespace Tests.Flows;

/// <summary>
/// A store asked to delete the partial uploads of a concatenation stops before it did, because its process died or
/// storage refused. Whatever happens next to the final upload, its partials must go too.
/// </summary>
[Collection<TusAzureFixture>]
public sealed class ConcatenationRecoveryTests(TusAzureFixture fixture) : TestBase
{
    // The key a deployed store wrote stays readable, so the tests name it instead of the constant.
    private const string _MarkKey = "tus_delete_partials";
    private const string _RawMetadata = "filename dGVzdC5iaW4=";

    private static readonly DateTimeOffset _Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(_Start);
    private readonly BlobProcessStop _process = new();
    private readonly BlobRequestFault _faults = new();
    private readonly BlobRequestCounter _counter = new();
    private readonly BlobWriteGate _commits = new(RequestMethod.Put, "blocklist");
    private readonly BlobWriteGate _metadataWrites = new(RequestMethod.Put, "metadata");
    private readonly byte[][] _contents = [new byte[300], new byte[200]];

    private readonly TusAzureStoreOptions _options = new()
    {
        ContainerName = "tusconcatrecovery",
        BlobPrefix = $"{Guid.NewGuid():N}/",
        DeletePartialFilesOnConcat = true,
    };

    private BlobContainerClient _container = null!;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var client = fixture.CreateBlobServiceClient();
        await new TusAzureContainerProvisioner(client, _options).ProvisionAsync(AbortToken);
        _container = client.GetBlobContainerClient(_options.ContainerName);

        foreach (var content in _contents)
        {
            Faker.Random.Bytes(content.Length).CopyTo(content, 0);
        }
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _commits.Dispose();
        _metadataWrites.Dispose();

        return base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData("commit", false)]
    [InlineData("commit", true)]
    [InlineData("first-delete", false)]
    [InlineData("first-delete", true)]
    [InlineData("last-delete", true)]
    public async Task should_delete_the_partials_in_the_next_pass_when_the_process_stopped_before_it_did(
        string stoppedAfter,
        bool removesFinishedUploads
    )
    {
        // given - a process that died once the final upload was stored, before or while it deleted the partials
        var (finalId, partialIds) = await _ConcatenateAndStopAsync(stoppedAfter);

        // when - a pass of another process runs
        var offered = new List<string>();
        var store = _CreateStore();
        var removed = removesFinishedUploads
            ? await store.RemoveExpiredUploadsAsync(
                (upload, _) =>
                {
                    offered.Add(upload.FileId);

                    return ValueTask.CompletedTask;
                },
                AbortToken
            )
            : await store.RemoveExpiredFilesAsync(AbortToken);

        // then - the partials are gone, and the final upload is what the client sent
        await _ShouldBeGoneAsync(partialIds);
        var metadata = await _ReadMetadataAsync(finalId);
        metadata.Should().NotContainKey(_MarkKey);
        metadata[TusAzureMetadata.PartialUploadsKey].Should().Be(string.Join(',', partialIds));
        metadata[TusAzureMetadata.RawMetadataKey].Should().Be(_RawMetadata);
        (await _ReadContentAsync(finalId)).Should().Equal([.. _contents[0], .. _contents[1]]);

        // and the pass removed no upload of its own, so it told nobody and counted nothing
        removed.Should().Be(0);
        offered.Should().BeEmpty();
    }

    [Fact]
    public async Task should_leave_no_mark_when_the_partials_were_deleted()
    {
        // given
        var store = _CreateStore(_counter);
        var partialIds = await _CreatePartialsAsync(store);
        _counter.Reset();

        // when
        var finalId = await store.CreateFinalFileAsync(partialIds, _RawMetadata, AbortToken);

        // then - the mark costs the one write that clears it
        await _ShouldBeGoneAsync(partialIds);
        (await _ReadMetadataAsync(finalId)).Should().NotContainKey(_MarkKey);
        _counter.Count("DELETE").Should().Be(2, "counts: {0}", _counter.Describe());
        _counter.Count(BlobRequestCounter.CommitBlockList).Should().Be(1);
        _counter.Count(BlobRequestCounter.SetMetadata).Should().Be(1);
    }

    [Fact]
    public async Task should_keep_the_partials_when_the_store_was_not_asked_to_delete_them()
    {
        // given
        _options.DeletePartialFilesOnConcat = false;
        var store = _CreateStore(_counter);
        var partialIds = await _CreatePartialsAsync(store);
        _counter.Reset();

        // when
        var finalId = await store.CreateFinalFileAsync(partialIds, _RawMetadata, AbortToken);
        _counter.Count(BlobRequestCounter.SetMetadata).Should().Be(0, "counts: {0}", _counter.Describe());
        await store.RemoveExpiredFilesAsync(AbortToken);
        await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        (await _ReadMetadataAsync(finalId)).Should().NotContainKey(_MarkKey);
        (await store.FileExistAsync(partialIds[0], AbortToken)).Should().BeTrue();
        (await store.FileExistAsync(partialIds[1], AbortToken)).Should().BeTrue();

        // and deleting the final upload reads nothing first
        _counter.Reset();
        await store.DeleteFileAsync(finalId, AbortToken);
        _counter.TotalRequests.Should().Be(1, "counts: {0}", _counter.Describe());
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("consumer")]
    [InlineData("pass")]
    public async Task should_delete_the_partials_with_the_final_upload_when_it_goes_first(string removedBy)
    {
        // given - a final upload whose partials are still there
        var (finalId, partialIds) = await _ConcatenateAndStopAsync("commit");
        var store = _CreateStore();

        // when - it is removed before any pass deleted them
        switch (removedBy)
        {
            case "consumer":
                var token = Guid.NewGuid();
                (await store.TryClaimAsync(finalId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
                (await store.TryRemoveClaimedAsync(finalId, token, AbortToken)).Should().BeTrue();

                break;
            case "pass":
                (await store.SetRetentionDeadlineAsync(finalId, _Start.AddDays(1), AbortToken)).Should().BeTrue();
                _clock.Advance(TimeSpan.FromDays(1));
                var removed = await store.RemoveExpiredUploadsAsync(
                    static (_, _) => ValueTask.CompletedTask,
                    AbortToken
                );
                removed.Should().Be(1);

                break;
            default:
                await store.DeleteFileAsync(finalId, AbortToken);

                break;
        }

        // then
        await _ShouldBeGoneAsync([finalId, .. partialIds]);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("consumer")]
    [InlineData("pass")]
    public async Task should_keep_the_final_upload_while_one_of_its_partials_cannot_be_deleted(string removedBy)
    {
        // given - storage that refuses to delete the first partial
        var store = _CreateStore(_faults);
        var partialIds = await _CreatePartialsAsync(store);
        _faults.Arm(BlobRequestFault.Delete(partialIds[0]));
        var finalId = await store.CreateFinalFileAsync(partialIds, _RawMetadata, AbortToken);
        await _ShouldBeGoneAsync([partialIds[1]]);
        (await _ReadMetadataAsync(finalId)).Should().ContainKey(_MarkKey);
        var token = Guid.NewGuid();
        (await store.SetRetentionDeadlineAsync(finalId, _Start.AddDays(1), AbortToken)).Should().BeTrue();

        if (removedBy is "consumer")
        {
            (await store.TryClaimAsync(finalId, token, TimeSpan.FromDays(3), AbortToken)).Should().BeTrue();
        }

        _clock.Advance(TimeSpan.FromDays(1));
        var remove = async () =>
        {
            switch (removedBy)
            {
                case "consumer":
                    (await store.TryRemoveClaimedAsync(finalId, token, AbortToken)).Should().BeTrue();

                    break;
                case "pass":
                    var removed = await store.RemoveExpiredUploadsAsync(
                        static (_, _) => ValueTask.CompletedTask,
                        AbortToken
                    );
                    removed.Should().Be(1);

                    break;
                default:
                    await store.DeleteFileAsync(finalId, AbortToken);

                    break;
            }
        };

        // when - a caller hears of the failure, and a pass logs it and counts nothing
        if (removedBy is "pass")
        {
            (await store.RemoveExpiredUploadsAsync(static (_, _) => ValueTask.CompletedTask, AbortToken))
                .Should()
                .Be(0);
        }
        else
        {
            await remove.Should().ThrowAsync<RequestFailedException>();
        }

        // then - the final upload still names the partial, so the next try deletes both
        (await _ReadMetadataAsync(finalId)).Should().ContainKey(_MarkKey);
        _faults.Disarm();
        await remove();
        await _ShouldBeGoneAsync([finalId, .. partialIds]);
    }

    [Fact]
    public async Task should_keep_what_a_consumer_wrote_while_a_pass_was_clearing_the_mark()
    {
        // given - a pass held at the write that clears the mark
        var (finalId, partialIds) = await _ConcatenateAndStopAsync("commit");
        var store = _CreateStore();
        _metadataWrites.Arm(finalId);
        var pass = _CreateStore(_metadataWrites).RemoveExpiredFilesAsync(AbortToken);
        await _metadataWrites.WaitForArrivalAsync(AbortToken);
        _metadataWrites.Disarm();

        // when - a consumer claims the final upload first
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(finalId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        _metadataWrites.ReleaseOne();
        await pass;

        // then - the claim holds, and the next pass clears the mark beside it
        await _ShouldBeGoneAsync(partialIds);
        (await _ReadMetadataAsync(finalId)).Should().ContainKey(_MarkKey);
        await store.RemoveExpiredFilesAsync(AbortToken);
        (await _ReadMetadataAsync(finalId)).Should().NotContainKey(_MarkKey);
        (await store.TryRenewClaimAsync(finalId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_bring_back_a_final_upload_deleted_while_a_pass_was_clearing_the_mark()
    {
        // given - a pass held at the write that clears the mark
        var (finalId, partialIds) = await _ConcatenateAndStopAsync("commit");
        _metadataWrites.Arm(finalId);
        var pass = _CreateStore(_metadataWrites).RemoveExpiredFilesAsync(AbortToken);
        await _metadataWrites.WaitForArrivalAsync(AbortToken);

        // when
        await _CreateStore().DeleteFileAsync(finalId, AbortToken);
        _metadataWrites.ReleaseOne();

        // then
        (await pass).Should().Be(0);
        await _ShouldBeGoneAsync([finalId, .. partialIds]);
    }

    [Fact]
    public async Task should_return_the_final_upload_when_the_caller_cancels_while_it_is_committed()
    {
        // given - a concatenation held at the commit that creates the final upload
        var ids = Substitute.For<ITusFileIdProvider>();
        ids.ValidateId(Arg.Any<string>()).Returns(true);
        ids.CreateId(Arg.Any<string>()).Returns("first", "second", "final");
        var store = _CreateStore(_commits, ids);
        var partialIds = await _CreatePartialsAsync(store);
        _commits.Arm("final");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var concatenation = store.CreateFinalFileAsync(partialIds, _RawMetadata, caller.Token);
        await _commits.WaitForArrivalAsync(AbortToken);

        // when
        await caller.CancelAsync();
        _commits.ReleaseOne();

        // then - the caller learns the id of the upload that is now stored
        (await concatenation).Should().Be("final");
        (await _ReadContentAsync("final")).Should().Equal([.. _contents[0], .. _contents[1]]);
        await _ShouldBeGoneAsync(partialIds);
    }

    /// <summary>Concatenates two partials in a process that stops right after the write named.</summary>
    private async Task<(string FinalId, string[] PartialIds)> _ConcatenateAndStopAsync(string stoppedAfter)
    {
        var store = _CreateStore(_process);
        var partialIds = await _CreatePartialsAsync(store);
        _process.StopAfter(
            stoppedAfter switch
            {
                "first-delete" => BlobProcessStop.IsDelete,
                "last-delete" => request =>
                    BlobProcessStop.IsDelete(request)
                    && request.Uri.Path.EndsWith("/" + partialIds[1], StringComparison.Ordinal),
                _ => BlobProcessStop.IsBlockListCommit,
            }
        );
        var finalId = await store.CreateFinalFileAsync(partialIds, _RawMetadata, AbortToken);
        _process.HasStopped.Should().BeTrue();

        return (finalId, partialIds);
    }

    private async Task<string[]> _CreatePartialsAsync(TusAzureStore store)
    {
        var ids = new string[_contents.Length];

        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = await store.CreatePartialFileAsync(_contents[i].Length, metadata: null, AbortToken);
            await using var stream = new MemoryStream(_contents[i], writable: false);
            await store.AppendDataAsync(ids[i], stream, AbortToken);
        }

        return ids;
    }

    private TusAzureStore _CreateStore(HttpPipelinePolicy? requests = null, ITusFileIdProvider? fileIds = null)
    {
        var clientOptions = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04);

        if (requests is not null)
        {
            clientOptions.AddPolicy(requests, HttpPipelinePosition.PerCall);
        }

        return new TusAzureStore(
            new BlobServiceClient(fixture.Container.GetConnectionString(), clientOptions),
            _options,
            fileIdProvider: fileIds,
            loggerFactory: LoggerFactory,
            timeProvider: _clock
        );
    }

    private async Task _ShouldBeGoneAsync(string[] fileIds)
    {
        foreach (var fileId in fileIds)
        {
            var exists = await _container.GetBlobClient(_options.BlobPrefix + fileId).ExistsAsync(AbortToken);
            exists.Value.Should().BeFalse("upload {0} was to be deleted", fileId);
        }
    }

    private async Task<IDictionary<string, string>> _ReadMetadataAsync(string fileId)
    {
        var properties = await _container
            .GetBlobClient(_options.BlobPrefix + fileId)
            .GetPropertiesAsync(cancellationToken: AbortToken);

        return properties.Value.Metadata;
    }

    private async Task<byte[]> _ReadContentAsync(string fileId)
    {
        var content = await _container.GetBlobClient(_options.BlobPrefix + fileId).DownloadContentAsync(AbortToken);

        return content.Value.Content.ToArray();
    }
}
