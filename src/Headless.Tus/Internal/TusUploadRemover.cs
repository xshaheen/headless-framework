// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;
using tusdotnet.Interfaces;

namespace Headless.Tus.Internal;

/// <summary>
/// Removes an upload the endpoint itself decided to remove: one whose content it refused.
/// </summary>
/// <remarks>
/// A removal is never tied to the request: the decision stands whether or not the client is still there, so a
/// client that disconnects must not keep the upload alive. It never throws either, because the answer to the
/// client was decided before it; a failure is logged, and the upload stays in the store. The application's observers
/// are told first, and one that throws is such a failure.
/// </remarks>
internal sealed partial class TusUploadRemover(
    ITusStore store,
    TusUploadLifecycle lifecycle,
    TusMetrics metrics,
    ILogger<TusUploadRemover> logger
)
{
    /// <summary>Removes the upload now.</summary>
    public async ValueTask RemoveAsync(string fileId)
    {
        // Without the termination extension the store cannot delete, and the upload stays where it is.
        if (store is not ITusTerminationStore terminationStore)
        {
            return;
        }

        try
        {
            if (lifecycle.HasObservers && store is ITusCreationStore creationStore)
            {
                var metadata = await creationStore
                    .GetUploadMetadataAsync(fileId, CancellationToken.None)
                    .ConfigureAwait(false);

                await lifecycle
                    .NotifyRemovingAsync(fileId, metadata, TusUploadRemovalReason.Refused, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            await terminationStore.DeleteFileAsync(fileId, CancellationToken.None).ConfigureAwait(false);

            metrics.UploadsRemoved(TusUploadRemovalReason.Refused);
        }
        catch (Exception exception)
        {
            LogUploadNotRemoved(logger, exception, fileId);
        }
    }

    [LoggerMessage(
        EventId = 3305,
        Level = LogLevel.Error,
        Message = "Could not remove upload {FileId}, which the upload endpoint decided to remove; it stays in the store"
    )]
    private static partial void LogUploadNotRemoved(ILogger logger, Exception exception, string fileId);
}
