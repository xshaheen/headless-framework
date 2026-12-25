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
        int retentionLockAttempts = 50
    )
    {
        var store = new TusFileSystemStore(
            new TusFileSystemStoreOptions { BaseDirectoryPath = _root.FullName },
            tenantScope,
            fileIdProvider: null,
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_finish_a_consumers_half_done_removal_without_telling_an_observer(bool dataFileWasDeleted)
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

        var offers = 0;

        // when - a pass on a restarted store
        var removed = await _Store()
            .RemoveExpiredUploadsAsync(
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
}
