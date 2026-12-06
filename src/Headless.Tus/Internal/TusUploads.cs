// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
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
    ITusFileLockProvider? fileLockProvider = null
) : ITusUploads
{
    /// <summary>The lock tusdotnet itself takes around a request that writes to an upload or deletes it.</summary>
    private readonly ITusFileLockProvider _fileLockProvider = fileLockProvider ?? InMemoryFileLockProvider.Instance;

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

    private async Task<TusUpload?> _FindForCallerAsync(
        string fileId,
        string endpointName,
        CancellationToken cancellationToken
    )
    {
        var endpoint = _RequireEndpoint(endpointName);

        var httpContext =
            httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException(
                $"{nameof(ITusUploads)}.{nameof(ITusUploads.FindAsync)} compares an upload with the caller of the "
                    + "current HTTP request, and there is no current request. Outside a request, call "
                    + $"{nameof(ITusUploads.FindUncheckedAsync)} and compare the upload's owner in the application."
            );

        var caller = await TusUploadBinding.ResolveCallerAsync(httpContext, endpoint).ConfigureAwait(false);

        if (caller is null || !binding.CanHaveUploads(caller, endpoint.AllowsTenantless))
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

    /// <summary>
    /// Returns the upload when it carries a stamp <paramref name="isWanted"/> accepts and holds every byte of a
    /// declared length.
    /// </summary>
    private async Task<TusUpload?> _FindFinishedAsync(
        string fileId,
        Func<TusUploadStamp, bool> isWanted,
        CancellationToken cancellationToken,
        bool lockHeld = false
    )
    {
        var rawMetadata = await binding.ReadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
        var stamp = TusUploadStamp.Read(rawMetadata);

        if (stamp is null || !isWanted(stamp))
        {
            return null;
        }

        var length = lockHeld
            ? await binding.ReadFinishedLengthAsync(fileId, cancellationToken).ConfigureAwait(false)
            : await _GetFinishedLengthAsync(fileId, cancellationToken).ConfigureAwait(false);

        if (length is null)
        {
            return null;
        }

        return new TusUpload(
            // The upload keeps the tenant it was stamped with, so it is read and deleted where it was found
            // whatever tenant is ambient by then.
            contentToken => _OpenContentAsync(fileId, stamp.TenantId, contentToken),
            deleteToken => _DeleteAsync(fileId, stamp.TenantId, deleteToken),
            keepToken => _KeepAsync(fileId, stamp.TenantId, keepToken)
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
            var file =
                await readableStore.GetFileAsync(fileId, cancellationToken).ConfigureAwait(false)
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
