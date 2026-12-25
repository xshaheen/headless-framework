// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.MultiTenancy;
using Headless.Tus;
using Microsoft.Extensions.DependencyInjection;
using tusdotnet.Stores;

namespace Tests.Endpoint;

/// <summary>
/// tusdotnet's disk store with the lifecycle and claim capabilities added in memory, so the endpoint's side of a
/// finished upload's retention and consumption runs without a storage server. Deadlines follow <paramref name="clock"/>; the expiry of an
/// unfinished upload follows the system clock, as the disk store itself does.
/// </summary>
internal sealed class RetainingDiskStore(string directory, TimeProvider clock)
    : TusDiskStore(directory),
        ITusUploadLifecycleStore,
        ITusUploadClaimStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _deadlines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Guid Token, DateTimeOffset ExpiresAt)> _claims =
    [
        with(StringComparer.Ordinal),
    ];

    /// <summary>Makes the next <see cref="SetRetentionDeadlineAsync"/> calls fail, as storage that is down does.</summary>
    public Exception? FailSet { get; set; }

    /// <summary>Makes the next claims fail after they were stored, as a call whose answer is lost does.</summary>
    public Exception? FailAfterClaim { get; set; }

    /// <summary>Makes the next releases fail without ending the claim.</summary>
    public Exception? FailRelease { get; set; }

    /// <summary>Makes the next removals under a claim fail before they remove anything.</summary>
    public Exception? FailRemove { get; set; }

    public bool IsClaimed(string fileId)
    {
        lock (_claims)
        {
            return _claims.ContainsKey(fileId);
        }
    }

    /// <summary>Gives the upload to another consumer, as happens to one that slept past its claim.</summary>
    public void TakeOver(string fileId)
    {
        lock (_claims)
        {
            _claims[fileId] = (Guid.NewGuid(), clock.GetUtcNow().AddDays(1));
        }
    }

    public async Task<bool> TryClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!await FileExistAsync(fileId, cancellationToken))
        {
            return false;
        }

        lock (_claims)
        {
            var now = clock.GetUtcNow();

            if (_claims.TryGetValue(fileId, out var held) && held.Token != claimToken && held.ExpiresAt > now)
            {
                return false;
            }

            _claims[fileId] = (claimToken, now + duration);
        }

        return FailAfterClaim is { } failure ? throw failure : true;
    }

    public async Task<bool> TryRenewClaimAsync(
        string fileId,
        Guid claimToken,
        TimeSpan duration,
        CancellationToken cancellationToken
    )
    {
        if (!await FileExistAsync(fileId, cancellationToken))
        {
            return false;
        }

        lock (_claims)
        {
            if (!_claims.TryGetValue(fileId, out var held) || held.Token != claimToken)
            {
                return false;
            }

            _claims[fileId] = (claimToken, clock.GetUtcNow() + duration);

            return true;
        }
    }

    public Task<bool> TryReleaseClaimAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        if (FailRelease is { } failure)
        {
            throw failure;
        }

        lock (_claims)
        {
            return Task.FromResult(
                _claims.TryGetValue(fileId, out var held) && held.Token == claimToken && _claims.Remove(fileId)
            );
        }
    }

    public async Task<bool> TryRemoveClaimedAsync(string fileId, Guid claimToken, CancellationToken cancellationToken)
    {
        if (FailRemove is { } failure)
        {
            throw failure;
        }

        if (!await TryReleaseClaimAsync(fileId, claimToken, cancellationToken))
        {
            return false;
        }

        await DeleteFileAsync(fileId, cancellationToken);
        _deadlines.TryRemove(fileId, out _);

        return true;
    }

    private bool _IsHeld(string fileId)
    {
        lock (_claims)
        {
            return _claims.TryGetValue(fileId, out var held) && held.ExpiresAt > clock.GetUtcNow();
        }
    }

    public async Task<bool> SetRetentionDeadlineAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    )
    {
        // A real store refuses a cancelled call, and the disk store's own calls do not all look at the token.
        cancellationToken.ThrowIfCancellationRequested();

        if (FailSet is { } failure)
        {
            throw failure;
        }

        if (
            !await FileExistAsync(fileId, cancellationToken)
            || await GetUploadLengthAsync(fileId, cancellationToken) is not { } length
            || length != await GetUploadOffsetAsync(fileId, cancellationToken)
        )
        {
            return false;
        }

        if (expiresAt is { } deadline)
        {
            _deadlines[fileId] = deadline;
        }
        else
        {
            _deadlines.TryRemove(fileId, out _);
        }

        return true;
    }

    public Task<DateTimeOffset?> GetRetentionDeadlineAsync(string fileId, CancellationToken cancellationToken)
    {
        return Task.FromResult<DateTimeOffset?>(_deadlines.TryGetValue(fileId, out var deadline) ? deadline : null);
    }

    public async Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    )
    {
        var removed = 0;
        var now = clock.GetUtcNow();
        var due = _deadlines
            .Where(entry => entry.Value <= now && !_IsHeld(entry.Key))
            .Select(static entry => (entry.Key, IsFinished: true));
        var abandoned = (await GetExpiredFilesAsync(cancellationToken)).Select(static id =>
            (Key: id, IsFinished: false)
        );

        foreach (var (fileId, isFinished) in due.Concat(abandoned).ToList())
        {
            var upload = new TusExpiredUpload
            {
                FileId = fileId,
                Metadata = await GetUploadMetadataAsync(fileId, cancellationToken),
                IsFinished = isFinished,
            };

            try
            {
                await beforeRemove(upload, cancellationToken);
            }
#pragma warning disable CA1031, ERP022 // The contract under test: an upload whose callback throws is kept, whatever it threw.
            catch (Exception)
            {
                continue;
            }
#pragma warning restore CA1031, ERP022

            await DeleteFileAsync(fileId, cancellationToken);
            _deadlines.TryRemove(fileId, out _);
            removed++;
        }

        return removed;
    }
}

/// <summary>
/// A store written before claims existed: it removes finished uploads on a deadline, and cannot hold one for a consumer.
/// </summary>
internal sealed class UnclaimableDiskStore(string directory) : TusDiskStore(directory), ITusUploadLifecycleStore
{
    public Task<bool> SetRetentionDeadlineAsync(
        string fileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken
    ) => Task.FromResult(true);

    public Task<DateTimeOffset?> GetRetentionDeadlineAsync(string fileId, CancellationToken cancellationToken) =>
        Task.FromResult<DateTimeOffset?>(null);

    public Task<int> RemoveExpiredUploadsAsync(
        Func<TusExpiredUpload, CancellationToken, ValueTask> beforeRemove,
        CancellationToken cancellationToken
    ) => Task.FromResult(0);
}

/// <summary>What <see cref="RecordingObserver"/> was told, and the failure it answers with while one is set.</summary>
internal sealed class ObserverLog
{
    private readonly ConcurrentQueue<ObservedRemoval> _removals = new();

    public IReadOnlyList<ObservedRemoval> Removals => [.. _removals];

    /// <summary>What the observer throws on every call, until a scenario clears it.</summary>
    public Exception? Failure { get; set; }

    public void Add(ObservedRemoval removal)
    {
        _removals.Enqueue(removal);
    }
}

/// <summary>One call to the observer: what it was given, and what was around it while it ran.</summary>
/// <param name="Removal">The removal the observer was told about.</param>
/// <param name="AmbientTenant">The id <see cref="ICurrentTenant"/> reported inside the call.</param>
/// <param name="FoundByTheApplication">Whether <see cref="ITusUploads"/> still returned the upload inside the call.</param>
internal sealed record ObservedRemoval(TusUploadRemoval Removal, string? AmbientTenant, bool FoundByTheApplication);

/// <summary>An application's observer: it records each call, with what the application could reach from inside it.</summary>
internal sealed class RecordingObserver(ObserverLog log, IServiceProvider services) : ITusUploadObserver
{
    public async ValueTask OnRemovingAsync(TusUploadRemoval removal, CancellationToken cancellationToken)
    {
        var upload = await services
            .GetRequiredService<ITusUploads>()
            .FindUncheckedAsync(removal.FileId, cancellationToken);

        log.Add(new ObservedRemoval(removal, services.GetService<ICurrentTenant>()?.Id, upload is not null));

        if (log.Failure is { } failure)
        {
            throw failure;
        }
    }
}
