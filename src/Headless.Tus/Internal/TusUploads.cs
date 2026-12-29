// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Parsers;

namespace Headless.Tus.Internal;

/// <summary>
/// Finds finished uploads for the application, with the same owner check its upload endpoints apply.
/// </summary>
internal sealed class TusUploads(
    ITusStore store,
    TusEndpointRegistry endpoints,
    TusUploadBinding binding,
    TusTenantScope tenantScope,
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider services,
    TimeProvider timeProvider,
    IGuidGenerator guidGenerator,
    ILogger<TusUploads> logger,
    ITusFileLockProvider? fileLockProvider = null
) : ITusUploads
{
    /// <summary>The lock tusdotnet itself takes around a request that writes to an upload or deletes it.</summary>
    private readonly ITusFileLockProvider _fileLockProvider = fileLockProvider ?? InMemoryFileLockProvider.Instance;

    private static readonly TimeSpan _MinClaimDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _MaxClaimDuration = TimeSpan.FromDays(1);

    private ICurrentTenant? _currentTenant;

    public Task<TusUpload?> FindAsync(string fileId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(fileId);

        return _FindForCallerAsync(fileId, Options.DefaultName, cancellationToken);
    }

    public Task<TusUpload?> FindAsync(string fileId, string endpointName, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(fileId);
        // The empty name is the default endpoint, as TusUpload.EndpointName reports it.
        Argument.IsNotNull(endpointName);

        return _FindForCallerAsync(fileId, endpointName, cancellationToken);
    }

    public async Task<TusUpload?> FindUncheckedAsync(string fileId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(fileId);

        if (!binding.IsScopedByTenant)
        {
            return await _FindFinishedAsync(fileId, static _ => true, cancellationToken).ConfigureAwait(false);
        }

        var tenantId = _AmbientTenantId() ?? throw _MissingTenant();

        // A store that keeps uploads per tenant already looks nowhere else. Any other store holds every tenant's
        // uploads side by side, so the stamp decides.
        using (tenantScope.Bind(tenantId))
        {
            return await _FindFinishedAsync(
                    fileId,
                    stamp => string.Equals(stamp.TenantId, tenantId, StringComparison.Ordinal),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    public async Task<TusUpload?> FindUncheckedAsync(
        string fileId,
        string endpointName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fileId);
        // The empty name is the default endpoint, which has no other lookup that reaches a tenantless upload.
        Argument.IsNotNull(endpointName);

        var endpoint = _RequireEndpoint(endpointName);

        if (!binding.IsScopedByTenant)
        {
            return await _FindFinishedAsync(
                    fileId,
                    stamp => string.Equals(stamp.Endpoint, endpointName, StringComparison.Ordinal),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var tenantId = _AmbientTenantId();

        if (tenantId is null && !endpoint.AllowsTenantless)
        {
            throw _MissingTenant();
        }

        // With no ambient tenant the lookup names the uploads kept outside any tenant, and only those.
        using (tenantScope.Bind(tenantId))
        {
            return await _FindFinishedAsync(
                    fileId,
                    stamp =>
                        string.Equals(stamp.Endpoint, endpointName, StringComparison.Ordinal)
                        && string.Equals(stamp.TenantId, tenantId, StringComparison.Ordinal),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The upload the current request has just finished, for its finish handlers. The request holds the upload's
    /// file lock, so the lock is not taken again. <see langword="null"/> for an upload that carries no stamp.
    /// </summary>
    public Task<TusUpload?> FindFinishedByThisRequestAsync(string fileId, CancellationToken cancellationToken)
    {
        return _FindFinishedAsync(fileId, static _ => true, cancellationToken, lockHeld: true);
    }

    private string? _AmbientTenantId()
    {
        // Resolved on first use, and only once uploads are scoped: the tenancy setup that turns scoping on
        // registers a current tenant, and a host that never scopes them may have none.
        var tenantId = (_currentTenant ??= services.GetRequiredService<ICurrentTenant>()).Id;

        return string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;
    }

    private static MissingTenantContextException _MissingTenant()
    {
        return new MissingTenantContextException(
            "Uploads are scoped by tenant, and an upload was looked up with no ambient tenant. Wrap the call in "
                + "ICurrentTenant.Change(tenantId) with the tenant the upload belongs to."
        );
    }

    private TusEndpointRegistration _RequireEndpoint(string endpointName)
    {
        if (!endpoints.TryGet(endpointName, out var endpoint))
        {
            throw new InvalidOperationException(
                endpointName.Length == 0
                    ? "The default upload endpoint is not declared. Call tus.AddUploadEndpoint(options => …) inside "
                        + "AddHeadlessTus, or pass the name of a declared endpoint."
                    : $"The upload endpoint \"{endpointName}\" is not declared. Call "
                        + $"tus.AddUploadEndpoint(\"{endpointName}\", …) inside AddHeadlessTus."
            );
        }

        return endpoint;
    }

    private async ValueTask<TusUploadStamp?> _ResolveCallerAsync(string endpointName)
    {
        var endpoint = _RequireEndpoint(endpointName);

        var httpContext = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException(
                $"{nameof(ITusUploads)} compares an upload with the caller of the "
                    + "current HTTP request, and there is no current request. Outside a request, call "
                    + $"{nameof(ITusUploads.FindUncheckedAsync)} and compare the upload's owner in the application."
            );

        var caller = await TusUploadBinding.ResolveCallerAsync(httpContext, endpoint).ConfigureAwait(false);

        return caller is not null && binding.CanHaveUploads(caller, endpoint.AllowsTenantless) ? caller : null;
    }

    private async Task<TusUpload?> _FindForCallerAsync(
        string fileId,
        string endpointName,
        CancellationToken cancellationToken
    )
    {
        var caller = await _ResolveCallerAsync(endpointName).ConfigureAwait(false);
        if (caller is null)
        {
            return null;
        }

        // The caller's tenant is named to the store, never read from the ambient one a second time: the lookup
        // must search the location the caller's own uploads were stored under.
        using (tenantScope.Bind(caller.TenantId))
        {
            return await _FindFinishedAsync(fileId, stamp => stamp == caller, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> TryConsumeAsync(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(fileId);
        Argument.IsNotNull(consume);

        var result = await TryConsumeAsync(
                fileId,
                async (upload, content, token) =>
                {
                    await consume(upload, content, token).ConfigureAwait(false);

                    return TusConsumeDecision.Remove(true);
                },
                options,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.Outcome is TusConsumeOutcome.Removed;
    }

    public async Task<TusConsumeResult<T>> TryConsumeAsync<T>(
        string fileId,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(fileId);
        Argument.IsNotNull(consume);
        Argument.IsNotNull(options);
        Argument.IsNotNull(options.EndpointName);
        Argument.IsInclusiveBetween(options.ClaimDuration, _MinClaimDuration, _MaxClaimDuration);
        cancellationToken.ThrowIfCancellationRequested();

        var caller = await _ResolveCallerAsync(options.EndpointName).ConfigureAwait(false);
        if (caller is null)
        {
            return TusConsumeResult<T>.Unavailable;
        }

        _ThrowIfNotConsumable();

        // Keep malformed and foreign ids out of the lock provider's resource names.
        using (tenantScope.Bind(caller.TenantId))
        {
            if (
                TusUploadStamp.Read(await binding.ReadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false))
                != caller
            )
            {
                return TusConsumeResult<T>.Unavailable;
            }
        }

        return store is ITusUploadClaimStore claimStore
            ? await _ConsumeUnderClaimAsync(claimStore, fileId, caller, consume, options, cancellationToken)
                .ConfigureAwait(false)
            : await _ConsumeUnderFileLockAsync(fileId, caller, consume, options, cancellationToken)
                .ConfigureAwait(false);
    }

    private void _ThrowIfNotConsumable()
    {
        if (store is ITusReadableStore and ITusUploadClaimStore)
        {
            return;
        }

        if (store is ITusUploadLifecycleStore)
        {
            // Its cleanup pass takes no file lock, so nothing would keep the pass from removing the upload under the
            // callback.
            throw new NotSupportedException(
                $"Consuming an upload requires the upload store {store.GetType().Name}, which removes finished uploads "
                    + $"on a deadline, to implement {nameof(ITusUploadClaimStore)} and {nameof(ITusReadableStore)}."
            );
        }

        if (store is not (ITusTerminationStore and ITusReadableStore))
        {
            throw new NotSupportedException("Consuming an upload requires a readable store with termination support.");
        }
    }

    private async Task<TusConsumeResult<T>> _ConsumeUnderClaimAsync<T>(
        ITusUploadClaimStore claimStore,
        string fileId,
        TusUploadStamp caller,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    )
    {
        await using var claim = new TusUploadClaim(
            claimStore,
            tenantScope,
            caller.TenantId,
            fileId,
            guidGenerator.Create(),
            options.ClaimDuration,
            timeProvider,
            logger
        );

        TusConsumeDecision<T> decision;

        try
        {
            var upload = await _ClaimAsync(claim, fileId, caller, cancellationToken).ConfigureAwait(false);
            if (upload is null)
            {
                return TusConsumeResult<T>.Unavailable;
            }

            decision = await _ProcessAsync(upload, consume, options.RequireSeekable, claim.WorkToken)
                .ConfigureAwait(false);

            if (!decision.KeepsUpload || claim.IsRemovalRequested)
            {
                // The consumer has accepted or refused the bytes even if its client disconnects now.
                await claim.TryRemoveAsync(CancellationToken.None).ConfigureAwait(false);

                return TusConsumeResult<T>.Removed(decision.Value);
            }
        }
        catch (Exception failure)
        {
            await claim.AbandonAsync(failure).ConfigureAwait(false);

            throw;
        }

        await claim.ReleaseAsync().ConfigureAwait(false);

        return TusConsumeResult<T>.Kept(decision.Value);
    }

    /// <summary>
    /// Takes the claim while holding the upload's file lock, so neither a last chunk that is still being verified nor
    /// a client's delete meets it. The endpoint refuses both for an upload that is claimed, so the lock ends here: a
    /// distributed lock held around the callback would block the upload for its whole lease after a crash.
    /// </summary>
    private async Task<TusUpload?> _ClaimAsync(
        TusUploadClaim claim,
        string fileId,
        TusUploadStamp caller,
        CancellationToken cancellationToken
    )
    {
        var fileLock = await _fileLockProvider.AquireLock(fileId).ConfigureAwait(false);
        if (!await fileLock.Lock().ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            TusUpload? upload;

            using (tenantScope.Bind(caller.TenantId))
            {
                upload = await _FindFinishedAsync(
                        fileId,
                        stamp => stamp == caller,
                        cancellationToken,
                        lockHeld: true,
                        deleteToken => _DeleteUnderClaimAsync(claim, fileId, caller.TenantId, deleteToken),
                        keepToken => _KeepUnderClaimAsync(claim, fileId, caller.TenantId, keepToken)
                    )
                    .ConfigureAwait(false);
            }

            return upload is not null && await claim.TryTakeAsync(cancellationToken).ConfigureAwait(false)
                ? upload
                : null;
        }
        finally
        {
            await fileLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    private async Task _DeleteUnderClaimAsync(
        TusUploadClaim claim,
        string fileId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        // The application may keep the upload it was given and delete it after the consumption kept it.
        if (!await claim.TryRemoveAsync(cancellationToken).ConfigureAwait(false))
        {
            await _DeleteAsync(fileId, tenantId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task _KeepUnderClaimAsync(
        TusUploadClaim claim,
        string fileId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        await claim.ConfirmAsync(cancellationToken).ConfigureAwait(false);
        await _KeepAsync(fileId, tenantId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// For a store that never removes a finished upload by itself, so the file lock alone keeps the upload for the
    /// callback.
    /// </summary>
    private async Task<TusConsumeResult<T>> _ConsumeUnderFileLockAsync<T>(
        string fileId,
        TusUploadStamp caller,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        TusConsumeOptions options,
        CancellationToken cancellationToken
    )
    {
        var fileLock = await _fileLockProvider.AquireLock(fileId).ConfigureAwait(false);
        if (!await fileLock.Lock().ConfigureAwait(false))
        {
            return TusConsumeResult<T>.Unavailable;
        }

        try
        {
            var lockLostToken = fileLock is ITusLeasedFileLock leased ? leased.LockLostToken : CancellationToken.None;
            var isRemoved = false;
            TusUpload? upload;

            using (tenantScope.Bind(caller.TenantId))
            {
                upload = await _FindFinishedAsync(
                        fileId,
                        stamp => stamp == caller,
                        cancellationToken,
                        lockHeld: true,
                        async deleteToken =>
                        {
                            if (lockLostToken.IsCancellationRequested)
                            {
                                throw new TusUploadClaimLostException(fileId);
                            }

                            await _DeleteAsync(fileId, caller.TenantId, deleteToken).ConfigureAwait(false);
                            isRemoved = true;
                        },
                        keepToken =>
                        {
                            if (lockLostToken.IsCancellationRequested)
                            {
                                throw new TusUploadClaimLostException(fileId);
                            }

                            return _KeepAsync(fileId, caller.TenantId, keepToken);
                        }
                    )
                    .ConfigureAwait(false);
            }

            if (upload is null)
            {
                return TusConsumeResult<T>.Unavailable;
            }

            if (lockLostToken.IsCancellationRequested)
            {
                throw new TusUploadClaimLostException(fileId);
            }

            using var workCts = lockLostToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lockLostToken)
                : null;
            var workToken = workCts?.Token ?? cancellationToken;

            TusConsumeDecision<T> decision;

            try
            {
                decision = await _ProcessAsync(upload, consume, options.RequireSeekable, workToken)
                    .ConfigureAwait(false);
            }
            catch (Exception failure) when (!isRemoved && lockLostToken.IsCancellationRequested)
            {
                if (
                    failure is TusUploadClaimLostException lost
                    && string.Equals(lost.FileId, fileId, StringComparison.Ordinal)
                )
                {
                    throw;
                }

                throw new TusUploadClaimLostException(fileId, failure);
            }

            if (!isRemoved && lockLostToken.IsCancellationRequested)
            {
                throw new TusUploadClaimLostException(fileId);
            }

            if (!isRemoved)
            {
                if (decision.KeepsUpload)
                {
                    return TusConsumeResult<T>.Kept(decision.Value);
                }

                // The consumer has accepted or refused the bytes even if its client disconnects now.
                await upload.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return TusConsumeResult<T>.Removed(decision.Value);
        }
        finally
        {
            await fileLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    private static async Task<TusConsumeDecision<T>> _ProcessAsync<T>(
        TusUpload upload,
        Func<TusUpload, Stream, CancellationToken, Task<TusConsumeDecision<T>>> consume,
        bool requireSeekable,
        CancellationToken cancellationToken
    )
    {
        await using var content = await upload.OpenContentAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!requireSeekable || content.CanSeek)
        {
            return _RequireDecision(await consume(upload, content, cancellationToken).ConfigureAwait(false));
        }

        await using var buffer = new FileBufferingReadStream(content, 64 * 1024, upload.Length, Path.GetTempPath);
        await buffer.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
        if (buffer.Length != upload.Length)
        {
            throw new EndOfStreamException("The upload ended before its declared length.");
        }

        buffer.Position = 0;
        return _RequireDecision(await consume(upload, buffer, cancellationToken).ConfigureAwait(false));
    }

    private static TusConsumeDecision<T> _RequireDecision<T>(TusConsumeDecision<T>? decision)
    {
        return decision
            ?? throw new InvalidOperationException(
                "The consume callback returned no decision. Return TusConsumeDecision.Remove(value) or "
                    + "TusConsumeDecision.Keep(value)."
            );
    }

    /// <summary>
    /// Returns the upload when it carries a stamp <paramref name="isWanted"/> accepts and holds every byte of a
    /// declared length.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="isWanted">Whether the caller may have an upload with this stamp.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <param name="lockHeld">Whether the caller already holds the upload's file lock.</param>
    /// <param name="delete">What <see cref="TusUpload.DeleteAsync"/> does, when it is not a plain delete.</param>
    /// <param name="keep">What <see cref="TusUpload.KeepAsync"/> does, when it is not a plain keep.</param>
    private async Task<TusUpload?> _FindFinishedAsync(
        string fileId,
        Func<TusUploadStamp, bool> isWanted,
        CancellationToken cancellationToken,
        bool lockHeld = false,
        Func<CancellationToken, Task>? delete = null,
        Func<CancellationToken, Task>? keep = null
    )
    {
        if (lockHeld)
        {
            // The previous holder could have removed or replaced this id after the first read.
            (store as ITusRequestSnapshotStore)?.ForgetRequestSnapshot(fileId);
        }

        var rawMetadata = await binding.ReadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
        var stamp = TusUploadStamp.Read(rawMetadata);

        if (stamp is null || !isWanted(stamp))
        {
            return null;
        }

        var length = lockHeld
            ? await binding.ReadCurrentFinishedLengthAsync(fileId, cancellationToken).ConfigureAwait(false)
            : await _GetFinishedLengthAsync(fileId, cancellationToken).ConfigureAwait(false);

        if (length is null)
        {
            return null;
        }

        return new TusUpload(
            // The upload keeps the tenant it was stamped with, so it is read and deleted where it was found
            // whatever tenant is ambient by then.
            contentToken => _OpenContentAsync(fileId, stamp.TenantId, contentToken),
            delete ?? (deleteToken => _DeleteAsync(fileId, stamp.TenantId, deleteToken)),
            keep ?? (keepToken => _KeepAsync(fileId, stamp.TenantId, keepToken))
        )
        {
            FileId = fileId,
            Length = length.Value,
            Metadata = TusUploadStamp.DecodeClientMetadata(rawMetadata),
            EndpointName = stamp.Endpoint,
            TenantId = stamp.TenantId,
            OwnerKey = stamp.OwnerKey,
            // Read under the tenant the caller of this method bound, which is the upload's own.
            ExpiresAt = store is ITusUploadLifecycleStore lifecycleStore
                ? await lifecycleStore.GetRetentionDeadlineAsync(fileId, cancellationToken).ConfigureAwait(false)
                : null,
        };
    }

    /// <summary>
    /// The upload's length when it is finished, read under the upload's file lock so the application is never
    /// given an upload whose client could still rewrite or delete it. <see langword="null"/> when the upload is not
    /// finished, and while another request holds the lock.
    /// </summary>
    private async Task<long?> _GetFinishedLengthAsync(string fileId, CancellationToken cancellationToken)
    {
        var fileLock = await _fileLockProvider.AquireLock(fileId).ConfigureAwait(false);

        if (!await fileLock.Lock().ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return await binding.ReadFinishedLengthAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await fileLock.ReleaseIfHeld().ConfigureAwait(false);
        }
    }

    private async Task<Stream> _OpenContentAsync(string fileId, string? tenantId, CancellationToken cancellationToken)
    {
        if (store is not ITusReadableStore readableStore)
        {
            throw new NotSupportedException(
                $"The upload store {store.GetType().Name} does not implement {nameof(ITusReadableStore)}, so an "
                    + "upload's content cannot be opened through it."
            );
        }

        using (tenantScope.Bind(tenantId))
        {
            var file = await readableStore.GetFileAsync(fileId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The upload {fileId} is no longer in the store.");

            return await file.GetContentAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task _DeleteAsync(string fileId, string? tenantId, CancellationToken cancellationToken)
    {
        if (store is not ITusTerminationStore terminationStore)
        {
            throw new NotSupportedException(
                $"The upload store {store.GetType().Name} does not implement {nameof(ITusTerminationStore)}, so "
                    + "an upload cannot be deleted through it."
            );
        }

        using (tenantScope.Bind(tenantId))
        {
            await terminationStore.DeleteFileAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task _KeepAsync(string fileId, string? tenantId, CancellationToken cancellationToken)
    {
        // A store that holds no deadline for a finished upload never removes one, so there is nothing to clear.
        if (store is not ITusUploadLifecycleStore lifecycleStore)
        {
            return;
        }

        using (tenantScope.Bind(tenantId))
        {
            if (
                !await lifecycleStore
                    .SetRetentionDeadlineAsync(fileId, expiresAt: null, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                throw new InvalidOperationException(
                    $"The upload {fileId} cannot be kept: it is no longer in the store, or its retention period "
                        + "passed and it is being removed."
                );
            }
        }
    }
}
