// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tus;
using tusdotnet.Interfaces;

namespace Tests;

/// <summary>
/// What every store that implements <see cref="ITusUploadLifecycleStore"/> must share: a finished upload holds a
/// removal deadline that can be cleared, a cleanup pass removes the finished uploads past theirs and no other, and
/// the pass hands each upload to its callback before removing it and keeps the upload when the callback throws.
/// </summary>
/// <remarks>
/// A backend's stores share their storage, so a pass also meets uploads other scenarios left behind. Each scenario
/// judges only the uploads it created, and its callback fails only for those.
/// </remarks>
public abstract class TusUploadLifecycleConformanceTestsBase<TStore>(ITusConformanceBackend<TStore> backend)
    : TusConformanceTestsBase<TStore>(backend)
    where TStore : class,
        ITusStore,
        ITusPipelineStore,
        ITusCreationStore,
        ITusCreationDeferLengthStore,
        ITusTerminationStore,
        ITusExpirationStore,
        ITusReadableStore,
        ITusConcatenationStore,
        ITusUploadLifecycleStore
{
    // Fixed instants on either side of every run, so no scenario reads the clock.
    private static readonly DateTimeOffset _LongAgo = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _FarAhead = new(2999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string _Metadata = "filename cmVwb3J0LnBkZg==,draft";

    [Fact]
    public virtual async Task should_record_replace_and_clear_a_finished_uploads_deadline()
    {
        // given - a finished upload, which starts with no deadline
        var fileId = await _CreateFinishedUploadAsync(Faker.Random.Bytes(300));
        (await Store.GetFinishedUploadExpirationAsync(fileId, AbortToken)).Should().BeNull();

        // when, then - a deadline is recorded
        (await Store.SetFinishedUploadExpirationAsync(fileId, _FarAhead, AbortToken))
            .Should()
            .BeTrue();
        (await Store.GetFinishedUploadExpirationAsync(fileId, AbortToken)).Should().Be(_FarAhead);

        // and replaced
        (await Store.SetFinishedUploadExpirationAsync(fileId, _FarAhead.AddDays(1), AbortToken))
            .Should()
            .BeTrue();
        (await Store.GetFinishedUploadExpirationAsync(fileId, AbortToken)).Should().Be(_FarAhead.AddDays(1));

        // and cleared, twice
        (await Store.SetFinishedUploadExpirationAsync(fileId, expiresAt: null, AbortToken))
            .Should()
            .BeTrue();
        (await Store.SetFinishedUploadExpirationAsync(fileId, expiresAt: null, AbortToken)).Should().BeTrue();
        (await Store.GetFinishedUploadExpirationAsync(fileId, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_refuse_a_deadline_for_an_upload_that_is_unfinished_or_missing()
    {
        // given - an upload with 100 of its 300 bytes, and an id no upload has
        var unfinished = await _CreateUnfinishedUploadAsync();
        var missing = Guid.NewGuid().ToString("N");

        // when
        var onUnfinished = await Store.SetFinishedUploadExpirationAsync(unfinished, _FarAhead, AbortToken);
        var onMissing = await Store.SetFinishedUploadExpirationAsync(missing, _FarAhead, AbortToken);

        // then - neither holds one
        onUnfinished.Should().BeFalse();
        onMissing.Should().BeFalse();
        (await Store.GetFinishedUploadExpirationAsync(unfinished, AbortToken)).Should().BeNull();
        (await Store.GetFinishedUploadExpirationAsync(missing, AbortToken)).Should().BeNull();
    }

    [Fact]
    public virtual async Task should_remove_only_the_finished_uploads_past_their_deadline_and_hand_each_to_the_callback_first()
    {
        // given - four finished uploads: one past its deadline, one before it, one whose passed deadline was
        // cleared, and one that never had any
        var content = Faker.Random.Bytes(300);
        var due = await _CreateFinishedUploadAsync(content);
        var notDue = await _CreateFinishedUploadAsync(content);
        var kept = await _CreateFinishedUploadAsync(content);
        var plain = await _CreateFinishedUploadAsync(content);
        await _SetDeadlineAsync(due, _LongAgo);
        await _SetDeadlineAsync(notDue, _FarAhead);
        await _SetDeadlineAsync(kept, _LongAgo);
        await _SetDeadlineAsync(kept, expiresAt: null);
        string[] own = [due, notDue, kept, plain];
        var offered = new List<TusExpiredUpload>();
        var existedWhenOffered = false;

        // when
        var removed = await Store.RemoveExpiredUploadsAsync(
            async (upload, cancellationToken) =>
            {
                if (own.Contains(upload.FileId, StringComparer.Ordinal))
                {
                    offered.Add(upload);
                    existedWhenOffered = await Store.FileExistAsync(upload.FileId, cancellationToken);
                }
            },
            AbortToken
        );

        // then - the callback was handed the one that was due, as stored and while it was still there
        removed.Should().BeGreaterThanOrEqualTo(1);
        var upload = offered.Should().ContainSingle().Which;
        upload.FileId.Should().Be(due);
        upload.IsFinished.Should().BeTrue();
        upload.Metadata.Should().Be(_Metadata);
        existedWhenOffered.Should().BeTrue();

        // and only that one is gone
        (await Store.FileExistAsync(due, AbortToken))
            .Should()
            .BeFalse();

        foreach (var fileId in (string[])[notDue, kept, plain])
        {
            (await Store.FileExistAsync(fileId, AbortToken)).Should().BeTrue();
            (await ReadContentAsync(fileId)).Should().Equal(content);
        }

        (await Store.GetFinishedUploadExpirationAsync(notDue, AbortToken)).Should().Be(_FarAhead);
    }

    [Fact]
    public virtual async Task should_keep_a_finished_upload_whose_callback_throws_and_offer_it_again_on_the_next_pass()
    {
        // given - a finished upload past its deadline, and a callback that fails for it
        var content = Faker.Random.Bytes(300);
        var fileId = await _CreateFinishedUploadAsync(content);
        await _SetDeadlineAsync(fileId, _LongAgo);
        var offers = 0;
        var fail = true;

        ValueTask beforeRemove(TusExpiredUpload upload, CancellationToken cancellationToken)
        {
            if (!string.Equals(upload.FileId, fileId, StringComparison.Ordinal))
            {
                return ValueTask.CompletedTask;
            }

            offers++;

            return fail
                ? ValueTask.FromException(new InvalidOperationException("the application could not record the removal"))
                : ValueTask.CompletedTask;
        }

        // when - a pass runs
        var act = () => Store.RemoveExpiredUploadsAsync(beforeRemove, AbortToken);

        // then - the pass does not fail, and the upload is whole
        await act.Should().NotThrowAsync();
        offers.Should().Be(1);
        (await ReadContentAsync(fileId)).Should().Equal(content);

        // when - the callback works again
        fail = false;
        _ = await Store.RemoveExpiredUploadsAsync(beforeRemove, AbortToken);

        // then - the upload was offered a second time and removed
        offers.Should().Be(2);
        (await Store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_hand_an_expired_unfinished_upload_to_the_callback_until_the_callback_accepts_it()
    {
        // given - an unfinished upload whose expiration passed, and a callback that fails for it
        var fileId = await _CreateUnfinishedUploadAsync();
        await Store.SetExpirationAsync(fileId, _LongAgo, AbortToken);
        var offered = new List<TusExpiredUpload>();
        var fail = true;

        ValueTask beforeRemove(TusExpiredUpload upload, CancellationToken cancellationToken)
        {
            if (!string.Equals(upload.FileId, fileId, StringComparison.Ordinal))
            {
                return ValueTask.CompletedTask;
            }

            offered.Add(upload);

            return fail
                ? ValueTask.FromException(new InvalidOperationException("the application could not record the removal"))
                : ValueTask.CompletedTask;
        }

        // when - a pass runs, and then another with a callback that works
        _ = await Store.RemoveExpiredUploadsAsync(beforeRemove, AbortToken);
        fail = false;
        _ = await Store.RemoveExpiredUploadsAsync(beforeRemove, AbortToken);

        // then - it was offered on both, as unfinished and with its metadata, and is gone after the second
        offered.Should().HaveCount(2);
        offered.Should().OnlyContain(static upload => !upload.IsFinished && upload.Metadata == _Metadata);
        (await Store.FileExistAsync(fileId, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_never_remove_a_finished_upload_through_the_tus_expiration_extension()
    {
        // given - a finished upload past its deadline
        var content = Faker.Random.Bytes(300);
        var fileId = await _CreateFinishedUploadAsync(content);
        await _SetDeadlineAsync(fileId, _LongAgo);

        // when - the pass that names no upload runs, as a host without the Headless cleanup job runs it
        var listed = (await Store.GetExpiredFilesAsync(AbortToken)).ToList();
        _ = await Store.RemoveExpiredFilesAsync(AbortToken);

        // then - nobody was told, so nothing was removed
        listed.Should().NotContain(fileId);
        (await ReadContentAsync(fileId)).Should().Equal(content);

        // and the deadline does not make tusdotnet answer the upload as expired
        (await Store.GetExpirationAsync(fileId, AbortToken))
            .Should()
            .BeNull();
    }

    private async Task _SetDeadlineAsync(string fileId, DateTimeOffset? expiresAt)
    {
        (await Store.SetFinishedUploadExpirationAsync(fileId, expiresAt, AbortToken)).Should().BeTrue();
    }

    private async Task<string> _CreateFinishedUploadAsync(byte[] content)
    {
        var fileId = await Store.CreateFileAsync(content.Length, _Metadata, AbortToken);

        await using var stream = new MemoryStream(content);
        await Store.AppendDataAsync(fileId, stream, AbortToken);

        return fileId;
    }

    /// <summary>Creates an upload that declares 300 bytes and holds the first 100.</summary>
    private async Task<string> _CreateUnfinishedUploadAsync()
    {
        var fileId = await Store.CreateFileAsync(300, _Metadata, AbortToken);

        await using var stream = new MemoryStream(Faker.Random.Bytes(100));
        await Store.AppendDataAsync(fileId, stream, AbortToken);

        return fileId;
    }
}
