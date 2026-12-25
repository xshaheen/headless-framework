// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Tests.Endpoint;
using tusdotnet;
using tusdotnet.Interfaces;
using tusdotnet.Models;

namespace Tests.FileSystem;

/// <summary>
/// A chunk with a declared checksum reaches the data file before anything verifies it. Its bytes count once the
/// verification accepts them, so a process that stops in between leaves an upload the client resumes at the chunk's
/// start.
/// </summary>
public sealed class TusFileSystemChecksumTests : TestBase
{
    private static readonly byte[] _First = [1, 2, 3];
    private static readonly byte[] _Second = [4, 5, 6, 7];

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("headless-tus-fs-checksum-");
    private readonly FakeTimeProvider _clock = new();
    private readonly HttpContextAccessor _accessor = new();
    private readonly TusUploadLifetimeScope _lifetimes = new();
    private readonly List<TusFileSystemStore> _stores = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        _root.Delete(recursive: true);
        await base.DisposeAsyncCore();
    }

    /// <summary>A store of a process that has just started.</summary>
    private TusFileSystemStore _Store()
    {
        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName },
            tenantScope: null,
            _lifetimes,
            fileIdProvider: null,
            fileLockProvider: null,
            LoggerFactory,
            _clock,
            _accessor,
            availableFreeSpace: null
        );
        _stores.Add(store);

        return store;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_resume_at_the_chunks_start_when_the_process_stopped_before_its_checksum_header_was_verified(
        bool throughPipe
    )
    {
        // given - an endpoint whose process dies between the last chunk's bytes and their verification
        var interrupted = InterruptedTusStore.Create(_Store(), nameof(ITusChecksumStore.VerifyChecksumAsync));
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                Map = endpoints =>
                    endpoints.MapTus(TusEndpointTestHost.Route, _ =>
                        Task.FromResult(
                            new DefaultTusConfiguration { Store = interrupted, UsePipelinesIfAvailable = throughPipe }
                        )
                    ),
            },
            AbortToken
        );
        var location = await host.CreateUploadAsync(_First.Length + _Second.Length);
        (await host.PatchAsync(location, _First, offset: 0)).Dispose();

        var patch = () => host.SendAsync(HttpMethod.Patch, location, request =>
            {
                request.Headers.Add("Upload-Offset", "3");
                request.Headers.Add("Upload-Checksum", $"sha1 {Convert.ToBase64String(_Sha1(_Second))}");
                request.Content = new ByteArrayContent([9, 9, 9, 9]);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            });
        await patch.Should().ThrowAsync<IOException>();

        // when - the client asks the restarted server for the offset and sends the chunk again
        var fileId = TusEndpointTestHost.FileIdOf(location);
        await _ResumeAsync(fileId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_resume_at_the_chunks_start_when_the_process_stopped_before_its_trailer_was_verified(
        bool throughPipe
    )
    {
        // given - a chunk that arrived with its trailer, and a process that died before verifying it
        var store = _Store();
        var fileId = await store.CreateFileAsync(_First.Length + _Second.Length, string.Empty, AbortToken);
        await _AppendAsync(store, fileId, _First);
        _accessor.HttpContext = TusTrailerRequest.Create(_Trailer(_Second));

        if (throughPipe)
        {
            await using var body = new MemoryStream([9, 9, 9, 9]);
            await store.AppendDataAsync(fileId, PipeReader.Create(body), AbortToken);
        }
        else
        {
            await _AppendAsync(store, fileId, [9, 9, 9, 9]);
        }

        _accessor.HttpContext = null;

        // when, then
        await _ResumeAsync(fileId);
    }

    /// <summary>Resumes an upload whose first chunk is verified and whose second one is not, and finishes it.</summary>
    private async Task _ResumeAsync(string fileId)
    {
        var store = _Store();
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(_First.Length);
        (await _ReadAsync(store, fileId)).Should().Equal(_First);

        await _AppendAsync(store, fileId, _Second);

        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(_First.Length + _Second.Length);
        (await _ReadAsync(store, fileId)).Should().Equal([.. _First, .. _Second]);
        _UnverifiedFile(fileId).Exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_find_no_file_when_a_delete_stopped_beside_an_unverified_chunk()
    {
        // given - a delete that removed the data file and died before it removed the rest
        var store = _Store();
        var fileId = await store.CreateFileAsync(_Second.Length, string.Empty, AbortToken);
        _accessor.HttpContext = TusTrailerRequest.Create(_Trailer(_Second));
        await _AppendAsync(store, fileId, _Second);
        _accessor.HttpContext = null;
        File.Delete(Path.Combine(_root.FullName, fileId));
        _UnverifiedFile(fileId).Exists.Should().BeTrue();

        // when
        var file = await store.GetFileAsync(fileId, AbortToken);

        // then
        file.Should().BeNull();
    }

    [Fact]
    public async Task should_end_the_content_before_an_unverified_chunk_that_arrived_after_the_file_was_asked_for()
    {
        // given - a reader that got the file, and a chunk stored before the reader opens the content
        var store = _Store();
        var fileId = await store.CreateFileAsync(_First.Length + _Second.Length, string.Empty, AbortToken);
        await _AppendAsync(store, fileId, _First);
        var file = await store.GetFileAsync(fileId, AbortToken);
        _accessor.HttpContext = TusTrailerRequest.Create(_Trailer(_Second));
        await _AppendAsync(store, fileId, _Second);

        // when
        var content = await _ReadAsync(file);

        // then
        content.Should().Equal(_First);
    }

    [Fact]
    public async Task should_close_the_data_file_when_opening_the_content_stops_part_way()
    {
        // given - a reader that leaves after the data file was opened and before the content's end is known
        var fileId = await _CreateWithUnverifiedChunkAsync();
        var file = await _Store().GetFileAsync(fileId, AbortToken);
        var open = () => file.GetContentAsync(new CancellationToken(canceled: true));
        await open.Should().ThrowAsync<OperationCanceledException>();

        // when - somebody needs the data file for themselves
        var openAlone = () =>
            File.Open(Path.Combine(_root.FullName, fileId), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                .Dispose();

        // then
        openAlone.Should().NotThrow();
    }

    [Fact]
    public async Task should_treat_an_upload_whose_last_chunk_is_unverified_as_unfinished_until_it_expires()
    {
        // given - an upload that holds all its bytes, the last of them unverified, on an endpoint with a retention that
        // is shorter than its expiration
        var fileId = await _CreateWithUnverifiedChunkAsync();
        var store = _Store();
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddHours(2), AbortToken);
        await File.WriteAllTextAsync(
            Path.Combine(_root.FullName, fileId + ".retention"),
            "pending 01:00:00",
            AbortToken
        );
        File.SetLastWriteTimeUtc(Path.Combine(_root.FullName, fileId), _clock.GetUtcNow().UtcDateTime);
        var offered = new List<TusExpiredUpload>();
        ValueTask onRemoval(TusExpiredUpload upload, CancellationToken cancellationToken)
        {
            offered.Add(upload);

            return ValueTask.CompletedTask;
        }

        // when, then - nobody can treat it as finished
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), TimeSpan.FromMinutes(5), AbortToken)).Should().BeFalse();
        (await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow(), AbortToken)).Should().BeFalse();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
        (await store.GetExpirationAsync(fileId, AbortToken)).Should().Be(_clock.GetUtcNow().AddHours(2));

        // when, then - its retention would have passed, its expiration has not
        _clock.Advance(TimeSpan.FromMinutes(90));
        (await store.RemoveExpiredUploadsAsync(onRemoval, AbortToken)).Should().Be(0);

        // when, then - it expires like any unfinished upload
        _clock.Advance(TimeSpan.FromMinutes(31));
        (await store.GetExpiredFilesAsync(AbortToken)).Should().Equal(fileId);
        (await store.RemoveExpiredUploadsAsync(onRemoval, AbortToken)).Should().Be(1);
        offered.Should().ContainSingle().Which.IsFinished.Should().BeFalse();
        _root.EnumerateFiles().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_count_a_chunk_only_when_its_verification_accepts_it(bool matches)
    {
        // given
        var fileId = await _CreateWithUnverifiedChunkAsync();
        var store = _Store();

        // when
        var verified = await store.VerifyChecksumAsync(
            fileId,
            "sha1",
            matches ? _Sha1(_Second) : _Sha1(_First),
            AbortToken
        );

        // then
        verified.Should().Be(matches);
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(matches ? 7 : 3);
        (await _ReadAsync(store, fileId)).Should().Equal(matches ? [.. _First, .. _Second] : _First);
        _UnverifiedFile(fileId).Exists.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 3)]
    public async Task should_count_a_chunk_without_its_announced_trailer_only_while_the_client_is_connected(
        bool disconnects,
        long expectedOffset
    )
    {
        // given - a client that announces a trailer and sends none
        var store = _Store();
        var fileId = await store.CreateFileAsync(_First.Length + _Second.Length, string.Empty, AbortToken);
        await _AppendAsync(store, fileId, _First);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _accessor.HttpContext = TusTrailerRequest.Create(checksum: null);

        // when
        await using (var body = new EndingStream(_Second, onEnd: disconnects ? request.Cancel : static () => { }))
        {
            await store.AppendDataAsync(fileId, body, request.Token);
        }

        // then - tusdotnet asks the store to discard the chunk of a client that left, and accepts the other one unasked
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(expectedOffset);
    }

    [Fact]
    public async Task should_finish_with_the_verified_bytes_when_the_length_is_declared_at_their_end()
    {
        // given - an upload without a length, whose second chunk was never verified
        var fileId = await _CreateWithUnverifiedChunkAsync(uploadLength: -1);
        var store = _Store();
        _clock.Advance(TimeSpan.FromDays(3));

        // when
        using (_lifetimes.Bind(new TusUploadLifetime(TimeSpan.FromDays(1), TimeSpan.FromHours(1))))
        {
            await store.SetUploadLengthAsync(fileId, _First.Length, AbortToken);
        }

        // then - and its retention counts from the declaration that finished it
        (await _ReadAsync(store, fileId)).Should().Equal(_First);
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(_clock.GetUtcNow().AddHours(1));
        _UnverifiedFile(fileId).Exists.Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_to_join_a_partial_upload_whose_last_chunk_is_unverified()
    {
        // given
        var store = _Store();
        var partial = await store.CreatePartialFileAsync(_Second.Length, string.Empty, AbortToken);
        _accessor.HttpContext = TusTrailerRequest.Create(_Trailer(_Second));
        await _AppendAsync(store, partial, _Second);
        _accessor.HttpContext = null;

        // when
        var join = () => store.CreateFinalFileAsync([partial], string.Empty, AbortToken);

        // then
        await join.Should().ThrowAsync<TusStoreException>().WithMessage("*is incomplete");
    }

    [Fact]
    public async Task should_count_no_byte_when_the_chunks_start_cannot_be_read()
    {
        // given - a damaged file where the chunk's start was
        var fileId = await _CreateWithUnverifiedChunkAsync();
        await File.WriteAllTextAsync(_UnverifiedFile(fileId).FullName, string.Empty, AbortToken);

        // when, then
        (await _Store().GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_write_no_file_for_a_chunk_without_a_declared_checksum()
    {
        // given
        var store = _Store();
        _accessor.HttpContext = new DefaultHttpContext();
        var fileId = await store.CreateFileAsync(_First.Length, string.Empty, AbortToken);
        var existedDuringTheAppend = false;

        // when
        await using (
            var body = new EndingStream(_First, onEnd: () => existedDuringTheAppend = _UnverifiedFile(fileId).Exists)
        )
        {
            await store.AppendDataAsync(fileId, body, AbortToken);
        }

        // then
        existedDuringTheAppend.Should().BeFalse();
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(_First.Length);
    }

    /// <summary>
    /// An upload with a verified first chunk and a second one whose process died before verifying it. The second chunk is
    /// what its trailer says, so only the missing verification keeps it from counting.
    /// </summary>
    private async Task<string> _CreateWithUnverifiedChunkAsync(long uploadLength = 7)
    {
        var store = _Store();
        var fileId = await store.CreateFileAsync(uploadLength, "filename Y2F0LnBuZw==", AbortToken);
        await _AppendAsync(store, fileId, _First);
        _accessor.HttpContext = TusTrailerRequest.Create(_Trailer(_Second));
        await _AppendAsync(store, fileId, _Second);
        _accessor.HttpContext = null;

        return fileId;
    }

    private FileInfo _UnverifiedFile(string fileId) => new(Path.Combine(_root.FullName, fileId + ".unverified"));

    private static async Task _AppendAsync(TusFileSystemStore store, string fileId, byte[] content)
    {
        await using var body = new MemoryStream(content);
        await store.AppendDataAsync(fileId, body, AbortToken);
    }

    private static async Task<byte[]> _ReadAsync(TusFileSystemStore store, string fileId)
    {
        var file = await store.GetFileAsync(fileId, AbortToken);
        file.Id.Should().Be(fileId);

        return await _ReadAsync(file);
    }

    private static async Task<byte[]> _ReadAsync(ITusFile file)
    {
        await using var content = await file.GetContentAsync(AbortToken);
        await using var copy = new MemoryStream();
        await content.CopyToAsync(copy, AbortToken);

        return copy.ToArray();
    }

    private static string _Trailer(byte[] content) => $"sha1 {Convert.ToBase64String(_Sha1(content))}";

#pragma warning disable CA5350 // Not a security use: sha1 is the checksum algorithm tus clients send and the disk store verifies.
    private static byte[] _Sha1(byte[] content) => SHA1.HashData(content);
#pragma warning restore CA5350

    /// <summary>A request body that says when its reader reached the end.</summary>
    private sealed class EndingStream(byte[] content, Action onEnd) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var read = await base.ReadAsync(buffer, cancellationToken);

            if (read == 0)
            {
                onEnd();
            }

            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
    }
}
