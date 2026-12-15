// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;
using tusdotnet.Models;

namespace Headless.Tus.Internal;

/// <summary>
/// Answers the two questions every check of an upload's owner starts from: who the caller of a request is, and
/// what the upload was stamped with. An upload endpoint and <see cref="ITusUploads"/> both ask here, so an
/// application's own lookup of an upload cannot answer differently from the endpoint that serves it.
/// </summary>
internal sealed class TusUploadBinding(ITusStore store, IOptions<TusTenantScopingOptions> tenantScoping)
{
    private static readonly object _CallerKey = new();

    /// <summary>Whether every upload belongs to a tenant and is stored under that tenant's location.</summary>
    public bool IsScopedByTenant => tenantScoping.Value.Enabled;

    /// <summary>
    /// Returns the stamp an upload created by this request gets, which is also what an upload the request names
    /// must carry, or <see langword="null"/> when the request has no owner.
    /// </summary>
    public static async ValueTask<TusUploadStamp?> ResolveCallerAsync(
        HttpContext context,
        TusEndpointRegistration endpoint
    )
    {
        // Resolved from the request's services: an application may register either one per request.
        var ownerKey = endpoint.OwnerKey is { } ownedBy
            ? await ownedBy(context).ConfigureAwait(false)
            : context.RequestServices.GetService<ICurrentUser>()?.UserId?.GetUnderlyingPrimitiveValue();

        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            return null;
        }

        var tenantId = context.RequestServices.GetService<ICurrentTenant>()?.Id;

        return new TusUploadStamp(endpoint.Name, ownerKey, string.IsNullOrEmpty(tenantId) ? null : tenantId);
    }

    /// <summary>
    /// Keeps the caller an upload endpoint resolved for <paramref name="context"/>, so the rest of the request
    /// reads it instead of resolving it again and possibly getting another answer.
    /// </summary>
    public static void RememberCaller(HttpContext context, TusUploadStamp? caller)
    {
        context.Items[_CallerKey] = new ResolvedCaller(caller);
    }

    /// <summary>
    /// The caller <see cref="RememberCaller"/> kept for the request, or a fresh resolution when the request did not
    /// come through a mapped upload endpoint.
    /// </summary>
    public static ValueTask<TusUploadStamp?> GetCallerAsync(HttpContext context, TusEndpointRegistration endpoint)
    {
        return context.Items.TryGetValue(_CallerKey, out var kept) && kept is ResolvedCaller resolved
            ? ValueTask.FromResult(resolved.Caller)
            : ResolveCallerAsync(context, endpoint);
    }

    /// <summary>
    /// Whether <paramref name="caller"/> can have an upload in the store at all. With uploads scoped by tenant
    /// every upload belongs to a tenant unless the endpoint allows tenantless requests, so a caller with no tenant
    /// on a tenant-only endpoint, or with a tenant id no upload can be stored under, has no upload to find. The
    /// store must not be asked for such a caller: a store that keeps uploads per tenant refuses to look outside one
    /// or under an invalid segment, and that refusal would read as a store failure.
    /// </summary>
    public bool CanHaveUploads(TusUploadStamp caller, bool allowsTenantless = false)
    {
        if (!IsScopedByTenant)
        {
            return true;
        }

        return caller.TenantId is null ? allowsTenantless : TenantStorageSegment.IsValid(caller.TenantId);
    }

    /// <summary>
    /// Reads the upload's metadata as the store keeps it, stamp included, in one read that also tells whether the
    /// upload exists.
    /// </summary>
    /// <returns>
    /// The stored metadata, or <see langword="null"/> when the upload does not exist, the id is one the store
    /// could not have issued, or the store keeps no metadata.
    /// </returns>
    public async Task<string?> ReadMetadataAsync(string? fileId, CancellationToken cancellationToken)
    {
        // Only a creation store keeps metadata, and without one no upload was ever stamped.
        if (string.IsNullOrEmpty(fileId) || store is not ITusCreationStore creationStore)
        {
            return null;
        }

        try
        {
            return await creationStore.GetUploadMetadataAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (TusStoreException)
        {
            // A store's own refusal of the id, for example one it could not have issued: no such upload.
            return null;
        }
    }

    /// <summary>
    /// The upload's length when it holds every byte of a declared length, which is how tusdotnet decides an upload
    /// is complete, otherwise <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The answer holds only while the caller has the upload's file lock. A write is not over when its bytes are
    /// stored: one that carries a checksum stores them first and verifies them afterwards, and a store takes them
    /// back when they do not match, so an upload read without the lock can look finished for a moment.
    /// </remarks>
    public Task<long?> ReadFinishedLengthAsync(string fileId, CancellationToken cancellationToken)
    {
        // Whatever this request read before taking the lock may be older than what its last holder wrote.
        (store as ITusRequestSnapshotStore)?.ForgetRequestSnapshot(fileId);

        return ReadCurrentFinishedLengthAsync(fileId, cancellationToken);
    }

    /// <summary>For a caller that already refreshed the upload under its file lock.</summary>
    public async Task<long?> ReadCurrentFinishedLengthAsync(string fileId, CancellationToken cancellationToken)
    {
        var length = await store.GetUploadLengthAsync(fileId, cancellationToken).ConfigureAwait(false);

        return
            length is not null
            && length == await store.GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false)
            ? length
            : null;
    }

    /// <summary>A resolved caller, which is <see langword="null"/> for a request with no owner.</summary>
    private sealed record ResolvedCaller(TusUploadStamp? Caller);
}
