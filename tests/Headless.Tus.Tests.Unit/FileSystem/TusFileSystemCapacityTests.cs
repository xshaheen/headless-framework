// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Tests.Endpoint;
using tusdotnet.Stores;

namespace Tests.FileSystem;

public sealed class TusFileSystemCapacityTests : TestBase
{
    private const long _Floor = 100;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("headless-tus-fs-capacity-");
    private readonly HttpContextAccessor _accessor = new();
    private TusFileSystemStore? _store;

    /// <summary>The free bytes the volume reports; a test sets it instead of filling a disk.</summary>
    private long _free = 1_000;

    protected override async ValueTask DisposeAsyncCore()
    {
        _store?.Dispose();
        _root.Delete(recursive: true);
        await base.DisposeAsyncCore();
    }

    private TusFileSystemStore _Store(long? floor = _Floor, TimeProvider? timeProvider = null) =>
        _store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName, MinimumFreeBytes = floor },
            tenantScope: null,
            lifetimeScope: null,
            fileIdProvider: null,
            fileLockProvider: null,
            LoggerFactory,
            timeProvider,
            _accessor,
            _ => _free
        );

    private static ValueTask<string?> _ReserveAsync(TusFileSystemStore store, HttpContext context, long bytes) =>
        ((ITusCapacityStore)store).ReserveCapacityAsync(context, bytes, AbortToken);

    [Fact]
    public async Task should_refuse_a_create_that_would_leave_less_than_the_floor()
    {
        // given
        var store = _Store();

        // when
        var fits = await _ReserveAsync(store, new DefaultHttpContext(), 900);
        var overflows = await _ReserveAsync(store, new DefaultHttpContext(), 1);

        // then - 1000 free minus 900 reserved leaves exactly the floor, and one byte more would not
        fits.Should().BeNull();
        overflows.Should().Contain("no room for 1 more bytes").And.Contain("keeps 100 bytes free");
    }

    [Fact]
    public async Task should_count_what_an_unfinished_upload_still_owes_and_release_it_as_bytes_arrive()
    {
        // given - an upload of 600 bytes, created under a reservation and holding none of them yet
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 600)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // when, then - its 600 owed bytes leave room for 300 more and no more
        (await _ReserveAsync(store, new DefaultHttpContext(), 301)).Should().NotBeNull();

        // when - 400 of its bytes arrive, which the volume reports as used
        await using (var body = new MemoryStream(new byte[400]))
        {
            await store.AppendDataAsync(fileId, body, AbortToken);
        }

        _free -= 400;

        // then - the upload owes 200, so the room is the same
        (await _ReserveAsync(store, new DefaultHttpContext(), 301)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 300)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_owe_again_the_bytes_an_unaccepted_chunk_gives_back(bool stoppedBeforeVerification)
    {
        // given - an upload of 600 bytes that all arrived in one chunk with a declared checksum
        var store = _Store();
        (await _ReserveAsync(store, new DefaultHttpContext(), 1)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = TusTrailerRequest.Create("sha1 AAAA");

        await using (var body = new MemoryStream(new byte[600]))
        {
            await store.AppendDataAsync(fileId, body, AbortToken);
        }

        _free -= 600;

        // when - the checksum does not match, or it was never verified and the next append drops the chunk
        if (stoppedBeforeVerification)
        {
            _accessor.HttpContext = null;
            await store.AppendDataAsync(fileId, Stream.Null, AbortToken);
        }
        else
        {
            (await store.VerifyChecksumAsync(fileId, "sha1", new byte[20], AbortToken)).Should().BeFalse();
        }

        _free += 600;

        // then - the upload owes its 600 bytes again, so 300 more is the most that fits beside the first reservation
        (await _ReserveAsync(store, new DefaultHttpContext(), 300)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 299)).Should().BeNull();
    }

    [Fact]
    public async Task should_keep_a_deferred_uploads_reservation_until_it_is_removed()
    {
        // given - an upload with a deferred length, created under a reservation of 500
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 500)).Should().BeNull();
        var fileId = await store.CreateFileAsync(-1, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // when, then - the reservation outlives the request: 400 more is the most that fits
        (await _ReserveAsync(store, new DefaultHttpContext(), 401)).Should().NotBeNull();

        // when - the upload is removed
        await store.DeleteFileAsync(fileId, AbortToken);

        // then
        (await _ReserveAsync(store, new DefaultHttpContext(), 900)).Should().BeNull();
    }

    [Fact]
    public async Task should_release_a_reservation_when_its_request_ends_without_creating_an_upload()
    {
        // given - a request reserved 900 bytes, then failed before the store created anything
        var store = _Store();
        var context = new DefaultHttpContext();
        (await _ReserveAsync(store, context, 900)).Should().BeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 1)).Should().NotBeNull();

        // when - the request ends, which disposes what it registered for disposal
        foreach (var reservation in context.Items.Values.OfType<IDisposable>())
        {
            reservation.Dispose();
        }

        // then
        (await _ReserveAsync(store, new DefaultHttpContext(), 900)).Should().BeNull();
    }

    [Fact]
    public async Task should_admit_every_create_when_no_floor_is_set()
    {
        // given
        var store = _Store(floor: null);
        _free = 0;

        // when
        var refusal = await _ReserveAsync(store, new DefaultHttpContext(), long.MaxValue);

        // then
        refusal.Should().BeNull();
    }

    [Fact]
    public async Task should_answer_507_through_the_registered_store_when_the_volume_cannot_keep_the_floor()
    {
        // given - a floor no volume can keep, on the store an application registers
        string? root = null;
        await using var host = await TusEndpointTestHost.StartAsync(
            new TusEndpointTestHostSetup
            {
                CreateStore = directory =>
                {
                    root = directory;

                    return new TusDiskStore(directory);
                },
                ConfigureTus = (tus, _) =>
                    tus.UseFileSystem(options =>
                        {
                            options.BaseDirectoryPath = root!;
                            options.MinimumFreeBytes = long.MaxValue / 2;
                        })
                        .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize),
            },
            AbortToken
        );

        // when
        using var response = await host.CreateAsync(10);

        // then - ignore the transient `.write-probe-*` file created by TusFileSystemProvisioner's background GateReadiness check.
        response.StatusCode.Should().Be(HttpStatusCode.InsufficientStorage);
        Directory
            .EnumerateFiles(host.Directory)
            .Should()
            .NotContain(static path => !Path.GetFileName(path).StartsWith(".write-probe-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_seed_owed_bytes_once_and_track_subsequent_operations_incrementally()
    {
        // given - a pre-existing unfinished upload on disk created before the first capacity check
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = _Store(timeProvider: clock);
        var preExistingId = await store.CreateFileAsync(200, string.Empty, AbortToken);

        // when - first reserve triggers the one-time cold-start scan (1000 free - 200 owed - 100 floor = 700 available)
        var context1 = new DefaultHttpContext();
        _accessor.HttpContext = context1;
        (await _ReserveAsync(store, context1, 701)).Should().NotBeNull();
        (await _ReserveAsync(store, context1, 300)).Should().BeNull();
        var declaredId = await store.CreateFileAsync(300, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // deferred-length upload reserving 200 bytes (remaining available: 200)
        var context2 = new DefaultHttpContext();
        _accessor.HttpContext = context2;
        (await _ReserveAsync(store, context2, 200)).Should().BeNull();
        var deferredId = await store.CreateFileAsync(-1, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // then - 200 preExisting + 300 declared + 200 deferred = 700 owed; only 200 fits
        (await _ReserveAsync(store, new DefaultHttpContext(), 201)).Should().NotBeNull();

        // when - append 150 bytes to declaredId (free drops by 150, owed drops by 150 -> available unchanged at 200)
        await using (var body = new MemoryStream(new byte[150]))
        {
            await store.AppendDataAsync(declaredId, body, AbortToken);
        }

        _free -= 150;
        var probeContext = new DefaultHttpContext();
        (await _ReserveAsync(store, new DefaultHttpContext(), 201)).Should().NotBeNull();
        (await _ReserveAsync(store, probeContext, 200)).Should().BeNull();

        foreach (var reservation in probeContext.Items.Values.OfType<IDisposable>())
        {
            reservation.Dispose();
        }

        // when - deferred upload declares a smaller final length (100 instead of 200 reserved -> 100 freed)
        await store.SetUploadLengthAsync(deferredId, 100, AbortToken);

        // then - remaining owed: 200 (preExisting) + 150 (declaredId) + 100 (deferredId) = 450; 850 - 450 - 100 = 300
        (await _ReserveAsync(store, new DefaultHttpContext(), 301)).Should().NotBeNull();

        // when - pre-existing upload is deleted (200 owed freed -> 500 available)
        await store.DeleteFileAsync(preExistingId, AbortToken);

        // then - 850 free - 250 owed - 100 floor = 500 available, with only the single initial scan
        (await _ReserveAsync(store, new DefaultHttpContext(), 501)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 500)).Should().BeNull();
        store.OwedScanCount.Should().Be(1);
    }

    [Fact]
    public async Task should_reconcile_on_refusal_after_cooldown_when_another_host_deletes_an_upload()
    {
        // given - an upload tracked by this host, then deleted out-of-band by another host sharing the volume
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = _Store(timeProvider: clock);
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 600)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // Simulate another host deleting the upload directly on disk
        foreach (var file in Directory.EnumerateFiles(_root.FullName, fileId + "*"))
        {
            File.Delete(file);
        }

        // Within the cooldown, refusal does not rescan
        (await _ReserveAsync(store, new DefaultHttpContext(), 500)).Should().NotBeNull();
        store.OwedScanCount.Should().Be(1);

        // when - cooldown elapses and a create would otherwise be refused
        clock.Advance(TimeSpan.FromSeconds(2));
        var refusal = await _ReserveAsync(store, new DefaultHttpContext(), 500);

        // then - reconciles once from disk and admits the request
        refusal.Should().BeNull();
        store.OwedScanCount.Should().Be(2);
    }

    [Fact]
    public async Task should_not_underflow_when_checking_very_large_create_requests()
    {
        // given - store with existing owed bytes
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 500)).Should().BeNull();
        await store.CreateFileAsync(500, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // when - request near long.MaxValue must be refused rather than wrapping signed long arithmetic
        var refusal = await _ReserveAsync(store, new DefaultHttpContext(), long.MaxValue);

        // then
        refusal.Should().NotBeNull();
    }

    [Fact]
    public async Task should_update_tracked_owed_bytes_for_pipe_appends_and_finished_uploads()
    {
        // given - store seeded and an upload of 400 bytes created under a reservation
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 400)).Should().BeNull();
        var fileId = await store.CreateFileAsync(400, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // when - finish the upload via PipeReader
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync(new byte[400], AbortToken);
        await pipe.Writer.CompleteAsync();
        await store.AppendDataAsync(fileId, pipe.Reader, AbortToken);
        _free -= 400;

        // then - finished upload owes 0 bytes (600 free - 100 floor = 500 available)
        (await _ReserveAsync(store, new DefaultHttpContext(), 501)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 500)).Should().BeNull();
        store.OwedScanCount.Should().Be(1);
    }

    [Fact]
    public async Task should_prune_externally_deleted_uploads_during_expired_upload_cleanup()
    {
        // given - a tracked upload whose files are removed out-of-band by another host
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = _Store(timeProvider: clock);
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 600)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        foreach (var file in Directory.EnumerateFiles(_root.FullName, fileId + "*"))
        {
            File.Delete(file);
        }

        // when - cleanup runs before the refusal cooldown elapses
        await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then - pruned tracked entry frees the 600 bytes without needing a refusal rescan
        (await _ReserveAsync(store, new DefaultHttpContext(), 900)).Should().BeNull();
        store.OwedScanCount.Should().Be(1);
    }

    [Fact]
    public async Task should_free_the_room_of_an_upload_whose_delete_stopped_on_another_host()
    {
        // given - a tracked upload, and another host that died once it had deleted the data file
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 600)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = null;
        File.Delete(Path.Combine(_root.FullName, fileId));

        // when - the pass that deletes what is left
        await store.RemoveExpiredFilesAsync(AbortToken);

        // then - its 600 bytes are free again without another scan
        (await _ReserveAsync(store, new DefaultHttpContext(), 900)).Should().BeNull();
        store.OwedScanCount.Should().Be(1);
    }

    [Fact]
    public async Task should_sync_owed_bytes_from_disk_when_append_fails_after_partial_write()
    {
        // given - seeded store with an upload larger than TusDiskBufferSize.Default (50 KiB) so partial bytes flush
        _free = 100_000;
        var store = _Store();
        var context = new DefaultHttpContext();
        _accessor.HttpContext = context;
        (await _ReserveAsync(store, context, 80_000)).Should().BeNull();
        var fileId = await store.CreateFileAsync(80_000, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // when - append writes > 50 KiB so TusDiskStore flushes a chunk, then throws IOException
        await using var failingStream = new FailingAfterBytesStream(60_000);
        var act = async () => await store.AppendDataAsync(fileId, failingStream, AbortToken);
        await act.Should().ThrowAsync<IOException>();

        var flushed = await store.GetUploadOffsetAsync(fileId, AbortToken);
        flushed.Should().BePositive();
        _free -= flushed;

        // then - synced offset keeps remaining room at 100_000 - 80_000 - 100 = 19_900
        (await _ReserveAsync(store, new DefaultHttpContext(), 19_901)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 19_900)).Should().BeNull();
    }

    [Fact]
    public async Task should_track_uploads_appended_before_first_capacity_check()
    {
        // given - upload created and partially appended BEFORE ReserveCapacityAsync ever seeds the tracker
        var store = _Store();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);

        await using (var body = new MemoryStream(new byte[250]))
        {
            await store.AppendDataAsync(fileId, body, AbortToken);
        }

        _free -= 250;

        // when & then - first capacity check seeds from disk (350 owed, 750 free, 100 floor -> 300 available)
        (await _ReserveAsync(store, new DefaultHttpContext(), 301)).Should().NotBeNull();
        (await _ReserveAsync(store, new DefaultHttpContext(), 300)).Should().BeNull();
        store.OwedScanCount.Should().Be(1);
    }

    [Fact]
    public async Task should_measure_reconcile_cooldown_on_monotonic_clock_when_wall_clock_steps_backward()
    {
        // given - wall clock jumps backward after initial scan while monotonic clock advances past the 1s cooldown
        var clock = new SkewableTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = _Store(timeProvider: clock);

        var ctx = new DefaultHttpContext();
        _accessor.HttpContext = ctx;
        (await _ReserveAsync(store, ctx, 600)).Should().BeNull();
        var fileId = await store.CreateFileAsync(600, string.Empty, AbortToken);
        _accessor.HttpContext = null;

        // Simulate another host deleting the upload on a shared volume
        File.Delete(Path.Combine(_root.FullName, fileId));
        File.Delete(Path.Combine(_root.FullName, fileId + ".uploadlength"));

        // Wall clock steps backward by 10 seconds (NTP jump), while monotonic time advances 2 seconds
        clock.UtcNow -= TimeSpan.FromSeconds(10);
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(2));

        // when - creating a 600-byte upload hits tracked refusal and should reconcile using monotonic elapsed time
        var refusal = await _ReserveAsync(store, new DefaultHttpContext(), 600);

        // then
        refusal.Should().BeNull();
        store.OwedScanCount.Should().Be(2);
    }

    private sealed class SkewableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _timestamp = 1_000_000;

        public DateTimeOffset UtcNow { get; set; } = start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override long GetTimestamp() => _timestamp;

        public void AdvanceMonotonic(TimeSpan delta) => _timestamp += delta.Ticks;
    }

    private sealed class FailingAfterBytesStream(int bytesBeforeThrow) : Stream
    {
        private int _sent;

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
            if (_sent < bytesBeforeThrow)
            {
                var chunk = Math.Min(count, bytesBeforeThrow - _sent);
                Array.Clear(buffer, offset, chunk);
                _sent += chunk;
                return chunk;
            }

            throw new IOException("simulated disconnect");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < bytesBeforeThrow)
            {
                var chunk = Math.Min(buffer.Length, bytesBeforeThrow - _sent);
                buffer.Span[..chunk].Clear();
                _sent += chunk;
                return ValueTask.FromResult(chunk);
            }

            return ValueTask.FromException<int>(new IOException("simulated disconnect"));
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
