// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using tusdotnet.Constants;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Models;
using tusdotnet.Models.Configuration;
using tusdotnet.Models.Expiration;

namespace Headless.Tus.Internal;

/// <summary>
/// Builds the tusdotnet configuration for one request to a mapped upload endpoint. It is the only place that
/// turns an endpoint's declaration into what tusdotnet runs.
/// </summary>
internal sealed class TusConfigurationFactory(
    ITusStore store,
    IOptionsMonitor<TusUploadEndpointOptions> options,
    TusUploadAuthorizer authorizer,
    TusContentCheck contentCheck,
    TusUploadFinishing finishing,
    TusUploadLifetimeScope lifetimeScope,
    TusMetrics metrics,
    ITusFileLockProvider? fileLockProvider = null
)
{
    public async Task<DefaultTusConfiguration> CreateAsync(HttpContext context, TusEndpointRegistration endpoint)
    {
        var endpointOptions = options.Get(endpoint.Name);

        _SetRequestBodyLimit(context, endpointOptions.MaxSize);

        var caller = await TusUploadBinding.GetCallerAsync(context, endpoint).ConfigureAwait(false);

        var lifetime = new TusUploadLifetime(endpointOptions.Expiration, endpointOptions.FinishedUploadRetention);
        var stampedStore = new TusStampedStore(store, caller, lifetimeScope, lifetime, bytes =>
            metrics.BytesReceived(endpoint.Name, bytes)
        );

        var configuration = new DefaultTusConfiguration
        {
            Store = stampedStore,
            MaxAllowedUploadSizeInBytesLong = endpointOptions.MaxSize,
            Expiration = new SlidingExpiration(endpointOptions.Expiration),
            AllowedExtensions = _ExtensionsOf(store, endpointOptions),
        };

        configuration.Events = new Events
        {
            OnAuthorizeAsync = async authorize =>
            {
                await authorizer.AuthorizeAsync(authorize, endpoint, caller).ConfigureAwait(false);

                if (!authorize.HasFailed && _RefuseDeclaredLengthAboveMaxSize(authorize, endpointOptions.MaxSize))
                {
                    metrics.UploadRefused(endpoint.Name, TusMetrics.StageCreate);
                }
            },
            OnBeforeDeleteAsync = authorizer.AuthorizeDeleteAsync,
            OnDeleteCompleteAsync = _ =>
            {
                metrics.UploadsRemoved(TusUploadRemovalReason.ClientDeleted);

                return Task.CompletedTask;
            },
            OnCreateCompleteAsync = _ =>
            {
                metrics.UploadCreated(endpoint.Name);

                // tusdotnet copies Location from its own response after this event. Leave the request path
                // untouched for authorization, finish handlers, and link generation elsewhere in the host.
                var prefix = endpointOptions.Prefix;
                if (
                    prefix.HasValue
                    && !context.Request.PathBase.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)
                )
                {
                    context.Response.OnStarting(() =>
                    {
                        var response = context.Response;
                        if (
                            response.StatusCode == StatusCodes.Status201Created
                            && response.Headers.Location.ToString() is ['/', ..] location
                        )
                        {
                            response.Headers.Location = prefix.Value + location;
                        }

                        return Task.CompletedTask;
                    });
                }

                return Task.CompletedTask;
            },
            OnFileCompleteAsync = complete =>
            {
                // Counted before the finish handlers: the upload is finished whether or not a handler fails.
                metrics.UploadFinished(endpoint.Name);

                return finishing.FinishAsync(complete.FileId, endpoint, lifetime, complete.HttpContext);
            },
            OnBeforeCreateAsync = async create =>
            {
                // Authorization has already refused a creating request that has no owner.
                await TusCreateValidation
                    .ValidateAsync(create, endpoint, endpointOptions, TusUploadStamp.RequireOwner(caller))
                    .ConfigureAwait(false);

                if (create.HasFailed)
                {
                    _CountRefusal(create, endpoint);

                    return;
                }

                if (store is ITusCapacityStore capacityStore)
                {
                    await _ReserveCapacityAsync(create, endpoint, capacityStore, endpointOptions.MaxSize)
                        .ConfigureAwait(false);
                }
            },
            OnBeforeWriteAsync = async write =>
            {
                if (await _ExceedsMaxSizeAsync(write, endpointOptions.MaxSize).ConfigureAwait(false))
                {
                    _CountRefusal(write, endpoint);

                    return;
                }

                await contentCheck
                    .CheckAsync(
                        write,
                        endpointOptions,
                        configuration.ClientReadTimeout,
                        // A write to the upload this request created is the data the creating request carries.
                        createdByThisRequest: string.Equals(
                            write.FileId,
                            stampedStore.CreatedFileId,
                            StringComparison.Ordinal
                        )
                    )
                    .ConfigureAwait(false);

                _CountRefusal(write, endpoint);
            },
        };

        // Left unset, tusdotnet locks a file within this process only.
        var lockProvider = fileLockProvider ?? InMemoryFileLockProvider.Instance;

        configuration.FileLockProvider = store is ITusRequestSnapshotStore snapshotStore
            ? new TusSnapshotRefreshingLockProvider(lockProvider, snapshotStore)
            : lockProvider;

        return configuration;
    }

    private void _CountRefusal(BeforeCreateContext context, TusEndpointRegistration endpoint)
    {
        if (context.HasFailed)
        {
            metrics.UploadRefused(endpoint.Name, TusMetrics.StageCreate);
        }
    }

    /// <summary>
    /// Asks the store for room after every other rule accepted the creating request, so a request refused for its
    /// content never holds a reservation. A deferred length reserves the endpoint's maximum size, the most the
    /// upload can grow to.
    /// </summary>
    private async Task _ReserveCapacityAsync(
        BeforeCreateContext context,
        TusEndpointRegistration endpoint,
        ITusCapacityStore capacityStore,
        long maxSize
    )
    {
        var bytes = context.UploadLengthIsDeferred ? maxSize : context.UploadLength;

        var refusal = await capacityStore
            .ReserveCapacityAsync(context.HttpContext, bytes, context.CancellationToken)
            .ConfigureAwait(false);

        if (refusal is null)
        {
            return;
        }

        context.FailRequest(HttpStatusCode.InsufficientStorage, refusal);
        metrics.UploadRefused(endpoint.Name, TusMetrics.StageCapacity);
    }

    private void _CountRefusal(BeforeWriteContext context, TusEndpointRegistration endpoint)
    {
        if (context.HasFailed)
        {
            metrics.UploadRefused(endpoint.Name, TusMetrics.StageWrite);
        }
    }

    /// <summary>
    /// Refuses a creating request that declares more bytes than the endpoint allows, with the same status tusdotnet
    /// would answer. tusdotnet checks the declared length only after authorization, and words its refusal in
    /// English whatever the request's culture, so the check runs here first, once the caller is authorized.
    /// </summary>
    /// <returns>Whether the request was refused.</returns>
    private static bool _RefuseDeclaredLengthAboveMaxSize(AuthorizeContext context, long maxSize)
    {
        // A malformed header is left to tusdotnet, which refuses it with its own 400.
        if (
            context.Intent != IntentType.CreateFile
            || !long.TryParse(
                context.HttpContext.Request.Headers[HeaderConstants.UploadLength],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var length
            )
            || length <= maxSize
        )
        {
            return false;
        }

        TusProtocol.Fail(
            context,
            HttpStatusCode.RequestEntityTooLarge,
            TusText.Refusal.DeclaredLengthTooLarge(length, maxSize, formatCulture: CultureInfo.InvariantCulture)
        );

        return true;
    }

    /// <summary>
    /// Refuses a write to an upload whose declared length the endpoint no longer allows. tusdotnet checks a length
    /// against the limit only when a request declares it, so an upload created under a higher limit could otherwise
    /// finish after the limit was lowered. It runs under the upload's file lock.
    /// </summary>
    private static async Task<bool> _ExceedsMaxSizeAsync(BeforeWriteContext context, long maxSize)
    {
        var length = await context
            .Store.GetUploadLengthAsync(context.FileId, context.CancellationToken)
            .ConfigureAwait(false);

        if (length is null || length <= maxSize)
        {
            return false;
        }

        context.FailRequest(
            HttpStatusCode.RequestEntityTooLarge,
            TusText.Refusal.StoredLengthTooLarge(length.Value, maxSize, formatCulture: CultureInfo.InvariantCulture)
        );

        return true;
    }

    /// <summary>
    /// The tus extensions the endpoint offers: the ones the host's store supports, except concatenation. tusdotnet
    /// would read them off the store it is given, but that store is the per-request wrapper, which implements
    /// every capability, so they are read off the host's store here. Leaving concatenation out stops tusdotnet
    /// from accepting an <c>Upload-Concat</c> request, not only from advertising the extension.
    /// </summary>
    private static TusExtensions _ExtensionsOf(ITusStore store, TusUploadEndpointOptions endpointOptions)
    {
        List<TusExtensions> extensions = [];

        if (store is ITusCreationStore)
        {
            extensions.Add(TusExtensions.Creation);

            if (endpointOptions.AllowCreationWithUpload)
            {
                extensions.Add(TusExtensions.CreationWithUpload);
            }
        }

        if (store is ITusCreationDeferLengthStore && endpointOptions.AllowDeferredLength)
        {
            extensions.Add(TusExtensions.CreationDeferLength);
        }

        if (store is ITusTerminationStore)
        {
            extensions.Add(TusExtensions.Termination);
        }

        if (store is ITusChecksumStore)
        {
            extensions.Add(TusExtensions.Checksum);
            extensions.Add(TusExtensions.ChecksumTrailer);
        }

        if (store is ITusExpirationStore)
        {
            extensions.Add(TusExtensions.Expiration);
        }

        return new TusExtensions([.. extensions]);
    }

    /// <summary>
    /// Makes the server accept a request body as large as the endpoint's uploads. tusdotnet leaves the server's
    /// limit alone, and a client may send a whole upload in one request, so the server default (30 MB on Kestrel)
    /// would refuse an upload the endpoint allows.
    /// </summary>
    private static void _SetRequestBodyLimit(HttpContext context, long maxSize)
    {
        // The feature is missing on a server that enforces no limit, and read-only once the body is being read.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = maxSize;
        }
    }
}
