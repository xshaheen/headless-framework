// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;

namespace Headless.Tus.Internal;

/// <summary>
/// What happens to an upload apart from its bytes: the application's observers are told before it is removed, and
/// a finished upload gets the removal deadline its endpoint asks for.
/// </summary>
internal sealed partial class TusUploadLifecycle(
    ITusStore store,
    TusEndpointRegistry endpoints,
    TusTenantScope tenantScope,
    IOptionsMonitor<TusUploadEndpointOptions> options,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<TusUploadLifecycle> logger
)
{
    /// <summary>Whether any endpoint has an observer, so a caller can skip reading an upload nobody is told about.</summary>
    public bool HasObservers => endpoints.HasObservers;

    /// <summary>
    /// Tells the observers of the upload's endpoint that the upload is about to be removed. Does nothing for an
    /// upload that carries no stamp, or whose endpoint is not declared or has no observer.
    /// </summary>
    /// <param name="fileId">The upload's file id.</param>
    /// <param name="storedMetadata">The upload's metadata as the store keeps it, stamp included.</param>
    /// <param name="reason">Why the upload is being removed.</param>
    /// <param name="cancellationToken">The token the observers are given.</param>
    /// <exception cref="Exception">An observer threw, so the upload must be kept.</exception>
    public async ValueTask NotifyRemovingAsync(
        string fileId,
        string? storedMetadata,
        TusUploadRemovalReason reason,
        CancellationToken cancellationToken
    )
    {
        if (
            !endpoints.HasObservers
            || TusUploadStamp.Read(storedMetadata) is not { } stamp
            || !endpoints.TryGet(stamp.Endpoint, out var endpoint)
            || endpoint.Observers.Count == 0
        )
        {
            return;
        }

        var removal = new TusUploadRemoval
        {
            FileId = fileId,
            Reason = reason,
            EndpointName = stamp.Endpoint,
            TenantId = stamp.TenantId,
            OwnerKey = stamp.OwnerKey,
            Metadata = TusUploadStamp.DecodeClientMetadata(storedMetadata),
        };

        // A scope of its own: a cleanup pass has no request, and a request's scope may already hold the state of
        // the work that led to the removal.
        var scope = scopeFactory.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            // The application's own tenant, for its queries, and the store's, for a lookup of the upload.
            using (scope.ServiceProvider.GetService<ICurrentTenant>()?.Change(stamp.TenantId))
            using (tenantScope.Bind(stamp.TenantId))
            {
                foreach (var observerType in endpoint.Observers)
                {
                    var observer = (ITusUploadObserver)scope.ServiceProvider.GetRequiredService(observerType);

                    await observer.OnRemovingAsync(removal, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Gives the upload that just finished the removal deadline its endpoint asks for, unless the store wrote it with
    /// the finish. A failure is logged and leaves the upload without the exact deadline.
    /// </summary>
    public async Task RecordFinishedAsync(string fileId, TusUploadLifetime lifetime)
    {
        if (
            lifetime is not { FinishedUploadRetention: { } retention, IsDeadlineRecorded: false }
            || store is not ITusUploadLifecycleStore lifecycleStore
        )
        {
            return;
        }

        try
        {
            // Not tied to the request: the upload is finished whether or not its client is still there.
            var recorded = await lifecycleStore
                .SetRetentionDeadlineAsync(
                    fileId,
                    TusUploadLifetime.After(timeProvider.GetUtcNow(), retention),
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            if (!recorded)
            {
                LogRetentionNotRecorded(logger, exception: null, fileId);
            }
        }
#pragma warning disable CA1031 // The upload is stored and its client is answered; a missing deadline only keeps it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRetentionNotRecorded(logger, exception, fileId);
        }
    }

    /// <summary>
    /// Fails when <paramref name="endpoint"/> asks for a retention the host's store cannot hold, so the mistake
    /// shows when the endpoint is mapped and not as finished uploads that are silently never removed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store does not implement <see cref="ITusUploadLifecycleStore"/>.</exception>
    public void EnsureRetentionSupported(TusEndpointRegistration endpoint)
    {
        if (options.Get(endpoint.Name).FinishedUploadRetention is not null && store is not ITusUploadLifecycleStore)
        {
            throw new InvalidOperationException(
                $"{endpoint.DisplayName} sets {nameof(TusUploadEndpointOptions.FinishedUploadRetention)}, and the "
                    + $"upload store {store.GetType().Name} does not implement {nameof(ITusUploadLifecycleStore)}, "
                    + "so it cannot hold a finished upload's removal deadline. Use a store that does, or leave the "
                    + "option unset."
            );
        }
    }

    [LoggerMessage(
        EventId = 3307,
        Level = LogLevel.Error,
        Message = "Could not record the retention deadline of finished upload {FileId}; nothing removes it unless the store kept a fallback deadline"
    )]
    private static partial void LogRetentionNotRecorded(ILogger logger, Exception? exception, string fileId);
}
