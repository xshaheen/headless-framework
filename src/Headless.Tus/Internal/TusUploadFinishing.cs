// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Tus.Internal;

/// <summary>
/// What runs when a request stores an upload's last byte: the removal deadline its endpoint asks for, then the
/// application's finish handlers, before tusdotnet answers the request.
/// </summary>
internal sealed partial class TusUploadFinishing(
    TusUploadLifecycle lifecycle,
    TusUploads uploads,
    TusTenantScope tenantScope,
    IServiceScopeFactory scopeFactory,
    ILogger<TusUploadFinishing> logger
)
{
    /// <summary>Runs the finishing steps for the upload the request just finished on <paramref name="endpoint"/>.</summary>
    /// <exception cref="TusFinishHandlerException">A finish handler threw; the endpoint answers <c>500</c>.</exception>
    public async Task FinishAsync(
        string fileId,
        TusEndpointRegistration endpoint,
        TusUploadLifetime lifetime,
        HttpContext httpContext
    )
    {
        // First, so a handler that keeps the upload clears the deadline this sets, and sees it in ExpiresAt.
        await lifecycle.RecordFinishedAsync(fileId, lifetime).ConfigureAwait(false);

        if (endpoint.FinishHandlers.Count == 0)
        {
            return;
        }

        // Not tied to the request: the upload is finished whether or not its client is still there.
        var upload = await uploads.FindFinishedByThisRequestAsync(fileId, CancellationToken.None).ConfigureAwait(false);

        if (upload is null)
        {
            LogUploadNotReadBack(logger, fileId);

            return;
        }

        var finished = new TusFinishedUpload { Upload = upload, HttpContext = httpContext };

        // A scope of its own, as for the observers: the handler's work is about the upload, not the request's state.
        var scope = scopeFactory.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            using (scope.ServiceProvider.GetService<ICurrentTenant>()?.Change(upload.TenantId))
            using (tenantScope.Bind(upload.TenantId))
            {
                foreach (var handlerType in endpoint.FinishHandlers)
                {
                    var handler = (ITusUploadFinishHandler)scope.ServiceProvider.GetRequiredService(handlerType);

                    try
                    {
                        await handler.OnFinishedAsync(finished, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        LogHandlerFailed(logger, exception, fileId, handlerType.Name);

                        throw new TusFinishHandlerException(exception);
                    }
                }
            }
        }
    }

    [LoggerMessage(
        EventId = 3315,
        Level = LogLevel.Error,
        Message = "Finish handler {Handler} failed for upload {FileId}; the upload stays finished and the handlers after it were not called"
    )]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string fileId, string handler);

    [LoggerMessage(
        EventId = 3316,
        Level = LogLevel.Warning,
        Message = "Finished upload {FileId} could not be read back, so its finish handlers were not called"
    )]
    private static partial void LogUploadNotReadBack(ILogger logger, string fileId);
}
