// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.Tus;
using Headless.Tus.Internal;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Models;

namespace Tests.FileSystem;

public sealed class TusFileSystemStoreTests : TestBase
{
    private const string _Metadata = "filename Y2F0LnBuZw==";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("headless-tus-fs-store-");
    private readonly FakeTimeProvider _clock = new();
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

    private TusFileSystemStore _Store(
        TusTenantScope? tenantScope = null,
        ITusFileLockProvider? locks = null,
        ITusFileIdProvider? fileIds = null,
        int retentionLockAttempts = 50
    )
    {
        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName },
            tenantScope,
            _lifetimes,
            fileIds,
            locks,
            LoggerFactory,
            _clock,
            httpContextAccessor: null,
            availableFreeSpace: null
        )
        {
            RetentionLockAttempts = retentionLockAttempts,
        };
        _stores.Add(store);

        return store;
    }

    private static async Task<string> _CreateFinishedAsync(TusFileSystemStore store)
    {
        var fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        await using var body = new MemoryStream([1, 2, 3]);
        await store.AppendDataAsync(fileId, body, AbortToken);

        return fileId;
    }

    private string _Path(string name) => Path.Combine(_root.FullName, name);

    [Fact]
    public async Task should_keep_an_upload_in_the_files_tusdotnets_disk_store_names()
    {
        // given - the store reads tusdotnet's sidecars directly, so a rename in tusdotnet must fail here first
        var store = _Store();

        // when
        var fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddHours(1), AbortToken);

        // then
        File.Exists(_Path(fileId)).Should().BeTrue();
        File.Exists(_Path(fileId + ".uploadlength")).Should().BeTrue();
        File.Exists(_Path(fileId + ".metadata")).Should().BeTrue();
        File.Exists(_Path(fileId + ".expiration")).Should().BeTrue();
        (await store.GetExpirationAsync(fileId, AbortToken)).Should().Be(_clock.GetUtcNow().AddHours(1));
    }

    [Fact]
    public async Task should_keep_a_tenants_uploads_in_its_own_folder_out_of_reach_of_other_tenants()
    {
        // given - uploads scoped by tenant
        var scope = new TusTenantScope(
            Options.Create(new TusTenantScopingOptions { Enabled = true }),
            Substitute.For<IServiceProvider>()
        );
        var store = _Store(scope);
        string fileId;

        // when - acme creates an upload
        using (scope.Bind("acme"))
        {
            fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        }

        // then - it lives under acme's folder, and globex and the uploads outside any tenant do not see it
        File.Exists(Path.Combine(_root.FullName, ".tenants", "acme", fileId)).Should().BeTrue();
        File.Exists(_Path(fileId)).Should().BeFalse();

        using (scope.Bind("globex"))
        {
            (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        }

        using (scope.Bind(null))
        {
            (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        }

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(_root.FullName, ".tenants", "acme"))
                .Should()
                .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task should_remove_a_tenants_finished_upload_past_its_deadline_in_a_pass_with_no_tenant()
    {
        // given - a finished upload of acme, past its deadline
        var scope = new TusTenantScope(
            Options.Create(new TusTenantScopingOptions { Enabled = true }),
            Substitute.For<IServiceProvider>()
        );
        var store = _Store(scope);
        string fileId;

        using (scope.Bind("acme"))
        {
            fileId = await _CreateFinishedAsync(store);
            (await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken))
                .Should()
                .BeTrue();
        }

        // when - a pass runs with no tenant bound
        var offered = new List<TusExpiredUpload>();
        var removed = await store.RemoveExpiredUploadsAsync(
            (upload, _) =>
            {
                offered.Add(upload);

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        // then - the pass found it in acme's folder and left nothing of it there
        removed.Should().Be(1);
        offered.Should().ContainSingle().Which.Metadata.Should().Be(_Metadata);
        Directory.EnumerateFiles(Path.Combine(_root.FullName, ".tenants", "acme")).Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_to_keep_an_upload_once_a_pass_is_removing_it()
    {
        // given - a finished upload past its deadline
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        bool? keptDuringRemoval = null;

        // when - the application tries to keep it from inside the pass's observer
        var removed = await store.RemoveExpiredUploadsAsync(
            async (upload, cancellationToken) =>
                keptDuringRemoval = await store.SetRetentionDeadlineAsync(upload.FileId, null, cancellationToken),
            AbortToken
        );

        // then - the pass decided first, so the keep is refused and the removal goes ahead
        keptDuringRemoval.Should().BeFalse();
        removed.Should().Be(1);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_an_upload_whose_deadline_was_cleared_before_the_pass()
    {
        // given - a finished upload past its deadline, which the application kept
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        (await store.SetRetentionDeadlineAsync(fileId, null, AbortToken)).Should().BeTrue();

        // when
        var removed = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        removed.Should().Be(0);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_finish_on_the_next_pass_a_removal_whose_observer_threw_even_when_kept_meanwhile()
    {
        // given - a finished upload past its deadline, and an observer that fails once
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        var offers = 0;

        // when - the first pass commits to its removal and the observer throws
        var first = await store.RemoveExpiredUploadsAsync(
            (_, _) =>
            {
                offers++;

                throw new InvalidOperationException("database is down");
            },
            AbortToken
        );

        // then - the upload is kept for now, but no longer the application's to keep
        first.Should().Be(0);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await store.SetRetentionDeadlineAsync(fileId, null, AbortToken)).Should().BeFalse();

        // when - the next pass runs with a working observer
        var second = await store.RemoveExpiredUploadsAsync(
            (_, _) =>
            {
                offers++;

                return ValueTask.CompletedTask;
            },
            AbortToken
        );

        // then - the committed removal finished, and the observer was told each time
        second.Should().Be(1);
        offers.Should().Be(2);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_finish_a_removal_a_crashed_pass_committed()
    {
        // given - a finished upload with a far deadline, whose removal a pass committed before its process died
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddDays(30), AbortToken);
        await File.WriteAllTextAsync(_Path(fileId + ".removing"), string.Empty, AbortToken);
        var offered = new List<TusExpiredUpload>();

        // when - a pass on a restarted store
        var removed = await _Store()
            .RemoveExpiredUploadsAsync(
                (upload, _) =>
                {
                    offered.Add(upload);

                    return ValueTask.CompletedTask;
                },
                AbortToken
            );

        // then
        removed.Should().Be(1);
        offered.Should().ContainSingle().Which.IsFinished.Should().BeTrue();
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_a_deadline_across_a_restart()
    {
        // given
        var deadline = _clock.GetUtcNow().AddDays(7);
        var fileId = await _CreateFinishedAsync(_Store());
        await _Store().SetRetentionDeadlineAsync(fileId, deadline, AbortToken);

        // when
        var read = await _Store().GetRetentionDeadlineAsync(fileId, AbortToken);

        // then
        read.Should().Be(deadline);
    }

    [Fact]
    public async Task should_remove_the_stores_own_files_with_the_upload()
    {
        // given - a finished upload with a deadline
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddDays(1), AbortToken);

        // when
        await store.DeleteFileAsync(fileId, AbortToken);

        // then
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_remove_an_upload_a_crash_left_half_created_only_after_the_orphan_grace_period()
    {
        // given - two data files with no sidecars, last written 25 and 23 hours ago on the store's clock
        var store = _Store();
        var old = Guid.NewGuid().ToString("N");
        var recent = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(_Path(old), [1], AbortToken);
        await File.WriteAllBytesAsync(_Path(recent), [1], AbortToken);
        File.SetLastWriteTimeUtc(_Path(old), _clock.GetUtcNow().AddHours(-25).UtcDateTime);
        File.SetLastWriteTimeUtc(_Path(recent), _clock.GetUtcNow().AddHours(-23).UtcDateTime);

        // when
        var removed = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        removed.Should().Be(1);
        File.Exists(_Path(old)).Should().BeFalse();
        File.Exists(_Path(recent)).Should().BeTrue();
    }

    /// <summary>Binds the store calls to an endpoint that keeps a finished upload for <paramref name="retention"/>.</summary>
    private IDisposable _BindRetention(TimeSpan? retention) =>
        _lifetimes.Bind(new TusUploadLifetime(TimeSpan.FromDays(1), retention));

    [Fact]
    public async Task should_count_a_pending_retention_from_the_last_write_until_the_exact_deadline_is_recorded()
    {
        // given - an upload whose finish was never recorded, last written an hour ago
        var store = _Store();
        string fileId;

        using (_BindRetention(TimeSpan.FromHours(6)))
        {
            fileId = await _CreateFinishedAsync(store);
        }

        var lastWrite = _clock.GetUtcNow().AddHours(-1);
        File.SetLastWriteTimeUtc(_Path(fileId), lastWrite.UtcDateTime);

        // when, then
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(lastWrite.AddHours(6));

        // when, then - the exact deadline replaces it
        var exact = _clock.GetUtcNow().AddHours(2);
        (await store.SetRetentionDeadlineAsync(fileId, exact, AbortToken)).Should().BeTrue();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(exact);
    }

    [Fact]
    public async Task should_keep_an_upload_for_good_when_its_pending_retention_is_cleared()
    {
        // given
        var store = _Store();
        string fileId;

        using (_BindRetention(TimeSpan.FromHours(6)))
        {
            fileId = await _CreateFinishedAsync(store);
        }

        File.SetLastWriteTimeUtc(_Path(fileId), _clock.GetUtcNow().UtcDateTime);

        // when
        (await store.SetRetentionDeadlineAsync(fileId, expiresAt: null, AbortToken)).Should().BeTrue();
        _clock.Advance(TimeSpan.FromDays(30));
        var removed = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        removed.Should().Be(0);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_judge_an_unfinished_upload_by_its_expiry_when_its_retention_is_pending()
    {
        // given - an unfinished upload whose retention, counted from its last write, passed long ago
        var store = _Store();
        string fileId;

        using (_BindRetention(TimeSpan.FromHours(1)))
        {
            fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        }

        File.SetLastWriteTimeUtc(_Path(fileId), _clock.GetUtcNow().AddDays(-2).UtcDateTime);
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddHours(1), AbortToken);

        // when, then - not before its expiry
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
        (await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(0);

        // when, then - after it
        _clock.Advance(TimeSpan.FromHours(2));
        (await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(1);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 6)]
    [InlineData(6, null)]
    [InlineData(6, 48)]
    public async Task should_follow_the_retention_in_force_when_the_last_bytes_arrive(int? atCreation, int? atFinish)
    {
        // given - the endpoint's retention changes while an upload is in progress
        var store = _Store();
        string fileId;

        using (_BindRetention(atCreation is { } created ? TimeSpan.FromHours(created) : null))
        {
            fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        }

        // when
        using (_BindRetention(atFinish is { } finished ? TimeSpan.FromHours(finished) : null))
        {
            await using var body = new MemoryStream([1, 2, 3]);
            await store.AppendDataAsync(fileId, body, AbortToken);
        }

        // then
        var lastWrite = _clock.GetUtcNow();
        File.SetLastWriteTimeUtc(_Path(fileId), lastWrite.UtcDateTime);
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken))
            .Should()
            .Be(atFinish is { } hours ? lastWrite.AddHours(hours) : null);
        File.Exists(_Path(fileId + ".retention")).Should().Be(atFinish is not null);
    }

    [Fact]
    public async Task should_count_the_pending_retention_from_the_length_that_finished_the_upload()
    {
        // given - every byte arrived two days before the client declares the length
        var store = _Store();
        using var bound = _BindRetention(TimeSpan.FromHours(6));
        var fileId = await store.CreateFileAsync(-1, _Metadata, AbortToken);
        await using var body = new MemoryStream([1, 2, 3]);
        await store.AppendDataAsync(fileId, body, AbortToken);
        File.SetLastWriteTimeUtc(_Path(fileId), _clock.GetUtcNow().AddDays(-2).UtcDateTime);

        // when - the declaration finishes the upload, and its deadline is never recorded
        await store.SetUploadLengthAsync(fileId, 3, AbortToken);

        // then
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(_clock.GetUtcNow().AddHours(6));
    }

    [Theory]
    [InlineData(".retention")]
    [InlineData(".uploadlength")]
    public async Task should_never_leave_a_finished_empty_upload_without_its_retention(string failsToWrite)
    {
        // given - the creation of an empty upload stops at one of its writes
        var store = _Store(fileIds: new BlockedSidecarFileIds(_root.FullName, failsToWrite));
        using var bound = _BindRetention(TimeSpan.FromHours(6));

        // when
        var act = () => store.CreateFileAsync(0, _Metadata, AbortToken);
        await act.Should().ThrowAsync<Exception>();

        // then - it has no length yet, so it is not finished, and goes as a half-created upload does
        var fileId = BlockedSidecarFileIds.FileId;
        Directory.Delete(_Path(fileId + failsToWrite));
        (await store.GetUploadLengthAsync(fileId, AbortToken)).Should().BeNull();
        File.SetLastWriteTimeUtc(_Path(fileId), _clock.GetUtcNow().AddHours(-23).UtcDateTime);
        (await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(0);
        _clock.Advance(TimeSpan.FromHours(2));
        (await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken)).Should().Be(1);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_finish_an_empty_upload_with_its_retention_pending()
    {
        // given
        var store = _Store();
        using var bound = _BindRetention(TimeSpan.FromHours(6));

        // when
        var fileId = await store.CreateFileAsync(0, _Metadata, AbortToken);

        // then
        (await store.GetUploadLengthAsync(fileId, AbortToken)).Should().Be(0);
        (await File.ReadAllTextAsync(_Path(fileId + ".retention"), AbortToken)).Should().Be("pending 06:00:00");
    }

    [Fact]
    public async Task should_judge_an_unfinished_uploads_expiry_on_the_stores_clock()
    {
        // given - an unfinished upload that expires in an hour on the store's clock
        var store = _Store();
        var fileId = await store.CreateFileAsync(3, _Metadata, AbortToken);
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddHours(1), AbortToken);

        // when, then - not before the hour
        (await store.GetExpiredFilesAsync(AbortToken)).Should().BeEmpty();

        // when, then - after it
        _clock.Advance(TimeSpan.FromHours(2));
        (await store.GetExpiredFilesAsync(AbortToken)).Should().Equal(fileId);
        (await store.RemoveExpiredFilesAsync(AbortToken)).Should().Be(1);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_keep_when_a_pass_removed_the_upload_while_the_keep_waited_for_the_lock()
    {
        // given - a finished upload past its deadline, and a pass that runs whole while the keep waits for the lock
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        var removedWhileWaiting = 0;
        locks.WhileFirstHeld = async () =>
            removedWhileWaiting = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // when
        var kept = await store.SetRetentionDeadlineAsync(fileId, null, AbortToken);

        // then - the pass removed it while the keep waited, the keep is refused, and it wrote nothing beside it
        removedWhileWaiting.Should().Be(1);
        kept.Should().BeFalse();
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_leave_a_due_upload_to_a_later_pass_while_its_retention_lock_is_held()
    {
        // given - a finished upload past its deadline whose retention lock an application call holds
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        locks.Held.Add(fileId);

        // when
        var first = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then - the pass neither committed to nor removed it
        first.Should().Be(0);
        File.Exists(_Path(fileId + ".removing")).Should().BeFalse();
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();

        // when - the lock is free again
        locks.Held.Remove(fileId);
        var second = await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        second.Should().Be(1);
    }

    [Fact]
    public async Task should_give_up_setting_a_deadline_when_the_retention_lock_stays_held()
    {
        // given - a finished upload with a deadline, whose retention lock never frees
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks, retentionLockAttempts: 1);
        var fileId = await _CreateFinishedAsync(store);
        var deadline = _clock.GetUtcNow().AddDays(1);
        await store.SetRetentionDeadlineAsync(fileId, deadline, AbortToken);
        locks.Held.Add(fileId);

        // when
        var act = () => store.SetRetentionDeadlineAsync(fileId, null, AbortToken);

        // then - the call fails and the deadline stays
        await act.Should().ThrowAsync<TimeoutException>();
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().Be(deadline);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task should_finish_a_consumers_half_done_removal_without_telling_an_observer(
        bool dataFileWasDeleted,
        bool byProtocolPass
    )
    {
        // given - a consumer whose process died right after its removal was committed, on an upload with a far deadline
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        var token = Guid.NewGuid();
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddDays(30), AbortToken);
        (await store.TryClaimAsync(fileId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        locks.FailRelease = new IOException("the process died");
        var remove = () => store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await remove.Should().ThrowAsync<IOException>();
        locks.FailRelease = null;

        if (dataFileWasDeleted)
        {
            File.Delete(_Path(fileId));
        }

        // when - a pass of either kind on a restarted store
        var offers = 0;
        var restarted = _Store();
        var removed = byProtocolPass
            ? await restarted.RemoveExpiredFilesAsync(AbortToken)
            : await restarted.RemoveExpiredUploadsAsync(
                (_, _) =>
                {
                    offers++;

                    return ValueTask.CompletedTask;
                },
                AbortToken
            );

        // then - the upload was consumed, it did not expire
        offers.Should().Be(0);
        removed.Should().Be(0);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_finish_a_half_done_removal_when_its_consumer_repeats_it()
    {
        // given - a removal that was committed and stopped before it deleted anything
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        locks.FailRelease = new IOException("the lock service is down");
        var remove = () => store.TryRemoveClaimedAsync(fileId, token, AbortToken);
        await remove.Should().ThrowAsync<IOException>();
        locks.FailRelease = null;

        // when
        var byAnother = await store.TryRemoveClaimedAsync(fileId, Guid.NewGuid(), AbortToken);
        var repeated = await store.TryRemoveClaimedAsync(fileId, token, AbortToken);

        // then
        byAnother.Should().BeFalse();
        repeated.Should().BeTrue();
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_a_held_claim_as_lost_when_the_data_file_goes_during_the_removal()
    {
        // given - a consumer that commits its removal while the data file goes, as when a cleanup pass finds the
        // commitment and finishes the removal before the consumer's call does
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        locks.BeforeFirstLock = () =>
        {
            File.Delete(_Path(fileId));

            return Task.CompletedTask;
        };

        // when
        var removed = await store.TryRemoveClaimedAsync(fileId, token, AbortToken);

        // then - the claim was held to the end, and nothing of the upload is left
        removed.Should().BeTrue();
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_tell_no_observer_about_an_upload_somebody_removes_while_a_pass_waits(bool isConsumer)
    {
        // given - an overdue upload whose claim expired, and a pass that has decided to remove it but not committed
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks);
        var fileId = await _CreateFinishedAsync(store);
        var token = Guid.NewGuid();
        (await store.TryClaimAsync(fileId, token, TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(1), AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(6));
        locks.BeforeFirstLock = async () =>
        {
            if (!isConsumer)
            {
                // The application's own delete has got as far as the data file, which goes first.
                File.Delete(_Path(fileId));

                return;
            }

            // The late consumer's process dies right after its removal was committed.
            locks.FailRelease = new IOException("the process died");
            var remove = () => store.TryRemoveClaimedAsync(fileId, token, AbortToken);
            await remove.Should().ThrowAsync<IOException>();
            locks.FailRelease = null;
        };
        var offers = 0;
        ValueTask onRemoval(TusExpiredUpload upload, CancellationToken cancellationToken)
        {
            offers++;

            return ValueTask.CompletedTask;
        }

        // when - that pass, and the one after it, which clears what the application's delete left
        var removed = await store.RemoveExpiredUploadsAsync(onRemoval, AbortToken);
        removed += await store.RemoveExpiredUploadsAsync(onRemoval, AbortToken);

        // then - the upload was removed by somebody else, it did not expire
        offers.Should().Be(0);
        removed.Should().Be(0);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_reach_outside_its_folder_when_a_removal_names_a_malformed_id()
    {
        // given - another folder with a removal this token committed
        var store = _Store();
        var token = Guid.NewGuid();
        var sibling = Directory.CreateDirectory(_Path("sibling"));
        var name = Guid.NewGuid().ToString("N");
        var data = Path.Combine(sibling.FullName, name);
        await File.WriteAllTextAsync(data, "abc", AbortToken);
        await File.WriteAllTextAsync(data + ".removing", $"consumed {token:N}", AbortToken);

        // when
        var remove = () => store.TryRemoveClaimedAsync("sibling/" + name, token, AbortToken);

        // then
        await remove.Should().ThrowAsync<TusStoreException>();
        File.Exists(data).Should().BeTrue();
        File.Exists(data + ".removing").Should().BeTrue();
    }

    [Fact]
    public async Task should_name_the_claim_when_its_change_cannot_take_the_retention_lock()
    {
        // given - a finished upload whose retention lock another call never gives back
        var locks = new InterposedRetentionLocks();
        var store = _Store(locks: locks, retentionLockAttempts: 2);
        var fileId = await _CreateFinishedAsync(store);
        locks.Held.Add(fileId);

        // when
        var act = () => store.TryClaimAsync(fileId, Guid.NewGuid(), TimeSpan.FromMinutes(5), AbortToken);

        // then
        await act.Should().ThrowAsync<TimeoutException>().WithMessage("The claim of upload*");
    }

    [Fact]
    public async Task should_finish_a_removal_that_stopped_after_the_data_file_was_deleted()
    {
        // given - an upload being removed whose data file a stopped delete already removed, leaving its other files
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddDays(1), AbortToken);
        await File.WriteAllTextAsync(_Path(fileId + ".removing"), string.Empty, AbortToken);
        File.Delete(_Path(fileId));

        // when
        await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then - nothing of the upload is left
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_delete_what_a_stopped_delete_left_without_telling_an_observer(bool byProtocolPass)
    {
        // given - an upload with every file that can lie beside one, tusdotnet's written by tusdotnet itself, and a
        // delete whose process died once the data file was gone
        string[] own = [".retention", ".claim", ".reserved", ".unverified", ".removing"];
        var store = _Store();
        var fileId = await store.CreatePartialFileAsync(3, _Metadata, AbortToken);
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddDays(30), AbortToken);
        await using var body = new MemoryStream([1, 2, 3]);
        await store.AppendDataAsync(fileId, body, AbortToken);

        foreach (var extension in own)
        {
            await File.WriteAllTextAsync(_Path(fileId + extension), string.Empty, AbortToken);
            await File.WriteAllTextAsync(_Path($"{fileId}{extension}.tmp-0"), string.Empty, AbortToken);
        }

        File.Delete(_Path(fileId));

        // when - a pass of either kind on a restarted store
        var offers = 0;
        var restarted = _Store();
        var removed = byProtocolPass
            ? await restarted.RemoveExpiredFilesAsync(AbortToken)
            : await restarted.RemoveExpiredUploadsAsync(
                (_, _) =>
                {
                    offers++;

                    return ValueTask.CompletedTask;
                },
                AbortToken
            );

        // then - the upload was deleted, it did not expire
        offers.Should().Be(0);
        removed.Should().Be(0);
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_leave_no_file_of_a_deleted_upload_once_a_folder_with_the_name_of_one_is_gone()
    {
        // given - a claimed upload, and a folder where one of its files belongs, which a file delete refuses
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.TryClaimAsync(fileId, Guid.NewGuid(), TimeSpan.FromMinutes(5), AbortToken);
        Directory.CreateDirectory(_Path(fileId + ".retention"));

        // when - whether the delete stops at the folder or passes it by, a later pass runs once the folder is gone
        await Record.ExceptionAsync(() => store.DeleteFileAsync(fileId, AbortToken));
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        Directory.Delete(_Path(fileId + ".retention"));
        await _Store().RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        Directory.EnumerateFiles(_root.FullName).Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_no_file_but_those_of_an_upload_that_is_gone()
    {
        // given - an upload beside the temporary file of a stopped write, files the store does not know, and one file of
        // an upload that is gone
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        var gone = Guid.NewGuid().ToString("N");
        string[] others = [$"{fileId}.claim.tmp-0", "web.config", ".DS_Store", ".claim", $"{gone}.claim.bak"];

        foreach (var name in others)
        {
            await File.WriteAllTextAsync(_Path(name), string.Empty, AbortToken);
        }

        var kept = Directory.GetFiles(_root.FullName);
        await File.WriteAllTextAsync(_Path($"{gone}.claim"), string.Empty, AbortToken);

        // when
        await store.RemoveExpiredUploadsAsync((_, _) => ValueTask.CompletedTask, AbortToken);

        // then
        Directory.GetFiles(_root.FullName).Should().BeEquivalentTo(kept);
    }

    [Theory]
    [InlineData(".uploadlength")]
    [InlineData(".metadata")]
    [InlineData(".uploadconcat")]
    public async Task should_create_the_data_file_before_any_file_beside_it(string failsToWrite)
    {
        // given - a creation that stops at one of its writes. A pass deletes a file that has no data file beside it, so
        // a tusdotnet that changes this order must fail here first
        var store = _Store(fileIds: new BlockedSidecarFileIds(_root.FullName, failsToWrite));

        // when
        var create = () => store.CreatePartialFileAsync(3, _Metadata, AbortToken);
        await create.Should().ThrowAsync<Exception>();

        // then
        File.Exists(_Path(BlockedSidecarFileIds.FileId)).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_a_removal_whose_observers_were_not_told_to_the_pass_that_tells_them()
    {
        // given - a removal a pass committed and an observer refused
        var store = _Store();
        var fileId = await _CreateFinishedAsync(store);
        await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddMinutes(-1), AbortToken);
        await store.RemoveExpiredUploadsAsync((_, _) => throw new InvalidOperationException("refused"), AbortToken);

        // when - the pass that tells nobody
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then
        removed.Should().Be(0);
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
    }

    /// <summary>
    /// The default upload lock, except for the retention lock of the uploads in <see cref="Held"/>, which another
    /// caller holds, and a first retention lock request that finds the lock busy while
    /// <see cref="WhileFirstHeld"/> runs, as when a pass holds it.
    /// </summary>
    private sealed class InterposedRetentionLocks : ITusFileLockProvider
    {
        private const string _RetentionPrefix = "retention:";
        private int _fired;

        public HashSet<string> Held { get; } = [with(StringComparer.Ordinal)];

        public Func<Task>? WhileFirstHeld { get; set; }

        /// <summary>Runs once, before the next retention lock is taken.</summary>
        public Func<Task>? BeforeFirstLock { get; set; }

        /// <summary>Thrown when a retention lock is given back, after everything done under it was stored.</summary>
        public Exception? FailRelease { get; set; }

        public async Task<ITusFileLock> AquireLock(string fileId)
        {
            var inner = await InMemoryFileLockProvider.Instance.AquireLock(fileId);

            return fileId.StartsWith(_RetentionPrefix, StringComparison.Ordinal)
                ? new InterposedLock(this, fileId[_RetentionPrefix.Length..], inner)
                : inner;
        }

        private sealed class InterposedLock(InterposedRetentionLocks owner, string uploadId, ITusFileLock inner)
            : ITusFileLock
        {
            public async Task<bool> Lock()
            {
                if (owner.Held.Contains(uploadId))
                {
                    return false;
                }

                if (owner.WhileFirstHeld is { } whileHeld && Interlocked.Exchange(ref owner._fired, 1) == 0)
                {
                    await whileHeld();

                    return false;
                }

                if (owner.BeforeFirstLock is { } beforeLock)
                {
                    owner.BeforeFirstLock = null;
                    await beforeLock();
                }

                return await inner.Lock();
            }

            public async Task ReleaseIfHeld()
            {
                await inner.ReleaseIfHeld();

                if (owner.FailRelease is { } failure)
                {
                    throw failure;
                }
            }
        }
    }

    /// <summary>
    /// Names an upload and puts a folder where one of its files goes, so the store fails at that write and the upload
    /// stays as a crash there leaves it.
    /// </summary>
    private sealed class BlockedSidecarFileIds(string root, string extension) : ITusFileIdProvider
    {
        public const string FileId = "0123456789abcdef0123456789abcdef";

        public Task<string> CreateId(string metadata)
        {
            Directory.CreateDirectory(Path.Combine(root, FileId + extension));

            return Task.FromResult(FileId);
        }

        public Task<bool> ValidateId(string fileId) => Task.FromResult(true);
    }

    [Fact]
    public async Task should_ignore_set_expiration_for_missing_upload_without_creating_orphan_sidecar()
    {
        // given
        var scope = new TusTenantScope(
            Options.Create(new TusTenantScopingOptions { Enabled = true }),
            Substitute.For<IServiceProvider>()
        );
        var scopedStore = _Store(scope);
        var rootStore = _Store();
        var missingId = Guid.NewGuid().ToString("N");
        var expires = _clock.GetUtcNow().AddHours(1);

        // when - missing upload in root folder and in a new tenant whose folder does not exist yet
        await rootStore.SetExpirationAsync(missingId, expires, AbortToken);

        using (scope.Bind("new-tenant"))
        {
            await scopedStore.SetExpirationAsync(missingId, expires, AbortToken);
        }

        // then - no orphan .expiration sidecar was written and GetExpirationAsync returns null
        File.Exists(_Path(missingId + ".expiration")).Should().BeFalse();
        (await rootStore.GetExpirationAsync(missingId, AbortToken)).Should().BeNull();
        Directory.Exists(Path.Combine(_root.FullName, ".tenants", "new-tenant")).Should().BeFalse();
    }

    [Fact]
    public async Task should_handle_missing_tenant_folder_on_reads_and_delete_without_throwing()
    {
        // given - tenant scoping enabled for a tenant that has never created an upload yet
        var scope = new TusTenantScope(
            Options.Create(new TusTenantScopingOptions { Enabled = true }),
            Substitute.For<IServiceProvider>()
        );
        var store = _Store(scope);
        var missingId = Guid.NewGuid().ToString("N");

        using (scope.Bind("brand-new"))
        {
            // when & then
            (await store.GetUploadLengthAsync(missingId, AbortToken)).Should().BeNull();
            (await store.GetUploadOffsetAsync(missingId, AbortToken)).Should().Be(0);
            (await store.GetUploadMetadataAsync(missingId, AbortToken)).Should().BeNull();
            (await store.GetUploadConcatAsync(missingId, AbortToken)).Should().BeNull();
            (await store.GetExpirationAsync(missingId, AbortToken)).Should().BeNull();
            await store.DeleteFileAsync(missingId, AbortToken);
        }
    }

    [Fact]
    public async Task should_treat_upload_as_absent_when_data_file_is_gone_but_sidecars_remain()
    {
        // given - an upload whose data file was deleted while its sidecars remained on disk
        var store = _Store();
        var fileId = await store.CreatePartialFileAsync(10, "filename dGVzdC50eHQ=", AbortToken);
        await store.SetExpirationAsync(fileId, _clock.GetUtcNow().AddHours(1), AbortToken);
        File.Delete(_Path(fileId));

        File.Exists(_Path(fileId + ".metadata")).Should().BeTrue();
        File.Exists(_Path(fileId + ".uploadlength")).Should().BeTrue();
        File.Exists(_Path(fileId + ".expiration")).Should().BeTrue();
        File.Exists(_Path(fileId + ".uploadconcat")).Should().BeTrue();

        // when & then - every read reports the upload absent instead of exposing stale sidecars or throwing
        (await store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
        (await store.GetUploadMetadataAsync(fileId, AbortToken)).Should().BeNull();
        (await store.GetUploadLengthAsync(fileId, AbortToken)).Should().BeNull();
        (await store.GetUploadConcatAsync(fileId, AbortToken)).Should().BeNull();
        (await store.GetExpirationAsync(fileId, AbortToken)).Should().BeNull();
        (await store.GetUploadOffsetAsync(fileId, AbortToken)).Should().Be(0);
        (await store.GetRetentionDeadlineAsync(fileId, AbortToken)).Should().BeNull();
        (await store.SetRetentionDeadlineAsync(fileId, _clock.GetUtcNow().AddHours(2), AbortToken)).Should().BeFalse();
        (await store.TryClaimAsync(fileId, Guid.NewGuid(), TimeSpan.FromMinutes(1), AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_continue_removing_remaining_expired_files_when_one_file_fails()
    {
        // given - two expired unfinished uploads where acquiring the lock for the first one visited fails
        string? failedId = null;
        var lockProvider = Substitute.For<ITusFileLockProvider>();
        lockProvider
            .AquireLock(Arg.Any<string>())
            .Returns(call =>
            {
                var id = call.Arg<string>();
                failedId ??= id;

                if (string.Equals(id, failedId, StringComparison.Ordinal))
                {
                    return Task.FromException<ITusFileLock>(new IOException("lock backend unavailable"));
                }

                return InMemoryFileLockProvider.Instance.AquireLock(id);
            });

        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName },
            tenantScope: null,
            _lifetimes,
            fileIdProvider: null,
            lockProvider,
            LoggerFactory,
            _clock,
            httpContextAccessor: null,
            availableFreeSpace: null
        );

        var firstId = await store.CreateFileAsync(10, "filename YQ==", AbortToken);
        var secondId = await store.CreateFileAsync(10, "filename Yg==", AbortToken);
        var expiresAt = _clock.GetUtcNow().AddMinutes(1);
        await store.SetExpirationAsync(firstId, expiresAt, AbortToken);
        await store.SetExpirationAsync(secondId, expiresAt, AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(2));

        // when
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then - the failing upload stays while the remaining expired upload is still removed
        removed.Should().Be(1);
        failedId.Should().NotBeNull();
        var succeededId = string.Equals(failedId, firstId, StringComparison.Ordinal) ? secondId : firstId;
        (await store.FileExistAsync(failedId!, AbortToken)).Should().BeTrue();
        (await store.FileExistAsync(succeededId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_tus_store_exception_when_set_upload_length_targets_missing_upload()
    {
        // given
        var scope = new TusTenantScope(
            Options.Create(new TusTenantScopingOptions { Enabled = true }),
            Substitute.For<IServiceProvider>()
        );
        var rootStore = _Store();
        var scopedStore = _Store(scope);
        var missingId = Guid.NewGuid().ToString("N");

        // when & then - root folder
        var rootAct = async () => await rootStore.SetUploadLengthAsync(missingId, 100, AbortToken);
        await rootAct.Should().ThrowAsync<TusStoreException>();

        // when & then - uncreated tenant folder
        using (scope.Bind("missing-tenant"))
        {
            var tenantAct = async () => await scopedStore.SetUploadLengthAsync(missingId, 100, AbortToken);
            await tenantAct.Should().ThrowAsync<TusStoreException>();
        }
    }

    [Fact]
    public async Task should_not_overflow_during_expiry_sweep_when_orphan_grace_period_is_time_span_max_value()
    {
        // given - a half-created upload (data file with no metadata/expiration) and OrphanGracePeriod = TimeSpan.MaxValue
        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName, OrphanGracePeriod = TimeSpan.MaxValue },
            tenantScope: null,
            _lifetimes,
            fileIdProvider: null,
            fileLockProvider: null,
            LoggerFactory,
            _clock,
            httpContextAccessor: null,
            availableFreeSpace: null
        );
        _stores.Add(store);

        var orphanId = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(_Path(orphanId), [1, 2, 3], AbortToken);

        // when
        var expired = (await store.GetExpiredFilesAsync(AbortToken)).ToList();
        var removed = await store.RemoveExpiredFilesAsync(AbortToken);

        // then - does not throw ArgumentOutOfRangeException and skips the upload
        expired.Should().BeEmpty();
        removed.Should().Be(0);
    }
}
