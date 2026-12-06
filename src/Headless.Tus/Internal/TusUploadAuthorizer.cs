// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using tusdotnet.Models;
using tusdotnet.Models.Configuration;

namespace Headless.Tus.Internal;

/// <summary>
/// Decides, before tusdotnet touches the store, whether a request to an upload endpoint may go on: a request that
/// creates an upload needs an owner, and a request that names an upload must come from the endpoint, owner, and
/// tenant the upload was stamped with.
/// </summary>
/// <remarks>
/// It runs as tusdotnet's authorization event, which tusdotnet calls outside its own error handling: an exception
/// that leaves <see cref="AuthorizeAsync"/> becomes a 500, so every outcome is a refusal set on the context.
/// </remarks>
internal sealed partial class TusUploadAuthorizer(
    TusUploadBinding binding,
    TusUploadLifecycle lifecycle,
    ILogger<TusUploadAuthorizer> logger
)
{
    private const string _UploadMetadataHeader = "Upload-Metadata";

    /// <summary>Lets the request go on, or sets the refusal tusdotnet answers it with.</summary>
    /// <param name="context">tusdotnet's authorization context for the request.</param>
    /// <param name="endpoint">The endpoint serving the request.</param>
    /// <param name="caller">
    /// The stamp an upload created by this request gets, or <see langword="null"/> when the request has no owner.
    /// </param>
    public async Task AuthorizeAsync(AuthorizeContext context, TusEndpointRegistration endpoint, TusUploadStamp? caller)
    {
        // The intent, never the HTTP method: a client may send any intent as a POST that overrides its method.
        if (context.Intent == IntentType.GetOptions)
        {
            return;
        }

        if (caller is null)
        {
            await _RefuseWithoutOwnerAsync(context).ConfigureAwait(false);

            return;
        }

        if (context.Intent == IntentType.CreateFile)
        {
            if (_AuthorizeCreate(context, endpoint, caller))
            {
                await _AuthorizeCustomAsync(
                        context,
                        endpoint,
                        caller,
                        TusUploadOperation.Create,
                        fileId: null,
                        // Read off the request: tusdotnet has not parsed the header yet when it authorizes.
                        context.HttpContext.Request.Headers[_UploadMetadataHeader].ToString()
                    )
                    .ConfigureAwait(false);
            }

            return;
        }

        if (!binding.CanHaveUploads(caller, endpoint.AllowsTenantless))
        {
            _FailAsNotFound(context);

            return;
        }

        string? storedMetadata;

        try
        {
            storedMetadata = await binding
                .ReadMetadataAsync(context.FileId, context.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!context.CancellationToken.IsCancellationRequested)
            {
                LogStampReadFailed(logger, exception, context.FileId);
            }

            // Not "not found": the upload may well be the caller's, and a client told that it is gone gives it up.
            // A 503 on a write is a failure clients retry. A status request is different: a tus client asks the
            // same upload again only after 423, and takes any other failure as the loss of the upload, which it
            // then sends again from its first byte.
            if (context.Intent == IntentType.GetFileInfo)
            {
                TusProtocol.Fail(context, HttpStatusCode.Locked, "The upload store is not available.");
            }
            else
            {
                TusProtocol.Fail(context, HttpStatusCode.ServiceUnavailable, "The upload store is not available.");
            }

            return;
        }

        if (TusUploadStamp.Read(storedMetadata) != caller)
        {
            _FailAsNotFound(context);

            return;
        }

        if (_MapOperation(context.Intent) is { } operation)
        {
            await _AuthorizeCustomAsync(context, endpoint, caller, operation, context.FileId, storedMetadata)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refuses a client's request to delete an upload that holds every byte of its declared length. Such an upload
    /// is the application's: it may already have been given the upload, or keep it where it is, and nothing on
    /// the upload says which. An upload that still lacks bytes, or a declared length, stays its client's to cancel.
    /// </summary>
    /// <remarks>
    /// It runs as tusdotnet's before-delete event, under the upload's file lock, so the write that stores the
    /// upload's last byte cannot be in flight while it decides.
    /// </remarks>
    public async Task AuthorizeDeleteAsync(BeforeDeleteContext context)
    {
        var finishedLength = await binding
            .ReadFinishedLengthAsync(context.FileId, context.CancellationToken)
            .ConfigureAwait(false);

        if (finishedLength is not null)
        {
            context.FailRequest(
                HttpStatusCode.Forbidden,
                "The upload is complete, so it can no longer be deleted through this endpoint."
            );

            return;
        }

        if (!lifecycle.HasObservers)
        {
            return;
        }

        try
        {
            var storedMetadata = await binding
                .ReadMetadataAsync(context.FileId, context.CancellationToken)
                .ConfigureAwait(false);

            // Not tied to the request: tusdotnet deletes the upload whether or not its client is still there.
            await lifecycle
                .NotifyRemovingAsync(
                    context.FileId,
                    storedMetadata,
                    TusUploadRemovalReason.ClientDeleted,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever the observer threw, the answer is the same: the upload is kept.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogObserverRefusedDelete(logger, exception, context.FileId);
            context.FailRequest(HttpStatusCode.InternalServerError, "The upload could not be deleted.");
        }
    }

    [LoggerMessage(
        EventId = 3308,
        Level = LogLevel.Error,
        Message = "An upload observer failed before the client's delete of upload {FileId}; the upload is kept"
    )]
    private static partial void LogObserverRefusedDelete(ILogger logger, Exception exception, string fileId);

    private bool _AuthorizeCreate(AuthorizeContext context, TusEndpointRegistration endpoint, TusUploadStamp caller)
    {
        if (caller.OwnerKey.Length > TusUploadStamp.MaxOwnerKeyLength)
        {
            TusProtocol.Fail(
                context,
                HttpStatusCode.BadRequest,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The upload owner key is longer than {TusUploadStamp.MaxOwnerKeyLength} characters."
                )
            );

            return false;
        }

        if (!binding.IsScopedByTenant)
        {
            return true;
        }

        if (caller.TenantId is null)
        {
            if (endpoint.AllowsTenantless)
            {
                return true;
            }

            TusProtocol.Fail(context, HttpStatusCode.Forbidden, "The request has no tenant.");

            return false;
        }

        // A store that keeps uploads per tenant would refuse the id as a path segment after tusdotnet has already
        // run the create checks, and that refusal would surface as a server error.
        if (!TenantStorageSegment.IsValid(caller.TenantId))
        {
            TusProtocol.Fail(
                context,
                HttpStatusCode.Forbidden,
                "The request's tenant id cannot be used to store uploads."
            );

            return false;
        }

        return true;
    }

    private static async Task _AuthorizeCustomAsync(
        AuthorizeContext context,
        TusEndpointRegistration endpoint,
        TusUploadStamp caller,
        TusUploadOperation operation,
        string? fileId,
        string? rawMetadata
    )
    {
        if (endpoint.Authorizers.Count == 0)
        {
            return;
        }

        var request = new TusUploadAuthorizationRequest
        {
            Operation = operation,
            FileId = fileId,
            EndpointName = endpoint.Name,
            TenantId = caller.TenantId,
            OwnerKey = caller.OwnerKey,
            Metadata = TusUploadStamp.DecodeClientMetadata(rawMetadata),
            HttpContext = context.HttpContext,
        };

        foreach (var authorizerType in endpoint.Authorizers)
        {
            var customAuthorizer = (ITusUploadAuthorizer)
                context.HttpContext.RequestServices.GetRequiredService(authorizerType);
            var result = await customAuthorizer
                .AuthorizeAsync(request, context.CancellationToken)
                .ConfigureAwait(false);

            if (!result.IsAllowed)
            {
                var status = (HttpStatusCode)result.StatusCode.Value;

                if (status == HttpStatusCode.NotFound)
                {
                    context.HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
                }

                TusProtocol.Fail(context, status, result.Message);

                return;
            }
        }
    }

    private static TusUploadOperation? _MapOperation(IntentType intent)
    {
        return intent switch
        {
            IntentType.GetFileInfo => TusUploadOperation.ReadStatus,
            IntentType.WriteFile => TusUploadOperation.Write,
            IntentType.DeleteFile => TusUploadOperation.Delete,
            _ => null,
        };
    }

    /// <summary>
    /// Refuses a request that has no owner. A caller who is not signed in gets the host's own authentication
    /// challenge, so the response says how to sign in, as it would behind an authorization policy. A caller who is
    /// signed in gets 403, because signing in again would not give the request an owner.
    /// </summary>
    private static async Task _RefuseWithoutOwnerAsync(AuthorizeContext context)
    {
        const string message = "The request has no upload owner.";
        var httpContext = context.HttpContext;

        if (httpContext.User.Identity?.IsAuthenticated == true)
        {
            TusProtocol.Fail(context, HttpStatusCode.Forbidden, message);

            return;
        }

        var schemes = httpContext.RequestServices.GetService<IAuthenticationSchemeProvider>();

        if (schemes is null || await schemes.GetDefaultChallengeSchemeAsync().ConfigureAwait(false) is null)
        {
            TusProtocol.Fail(context, HttpStatusCode.Unauthorized, message);

            return;
        }

        // The scheme sets the status and its headers, such as WWW-Authenticate for a bearer token or a redirect to
        // the sign-in page for a cookie; tusdotnet then writes the response with that status.
        await httpContext.ChallengeAsync().ConfigureAwait(false);

        var challenged = (HttpStatusCode)httpContext.Response.StatusCode;

        if (challenged == HttpStatusCode.Unauthorized || (int)challenged is < 300 or >= 500)
        {
            TusProtocol.Fail(context, HttpStatusCode.Unauthorized, message);
        }
        else
        {
            TusProtocol.Fail(context, challenged);
        }
    }

    /// <summary>
    /// Refuses the request with the response tusdotnet itself gives for an upload that does not exist, so the
    /// answer tells a caller nothing about an upload that is not theirs.
    /// </summary>
    private static void _FailAsNotFound(AuthorizeContext context)
    {
        // tusdotnet's own 404 carries no-store whatever the request, and TusProtocol adds it only to a status
        // request.
        context.HttpContext.Response.Headers[HeaderNames.CacheControl] = "no-store";
        TusProtocol.Fail(context, HttpStatusCode.NotFound);
    }

    [LoggerMessage(
        EventId = 3285,
        Level = LogLevel.Error,
        Message = "Could not read upload {FileId} from the store to authorize the request; answered 503, or 423 to a status request"
    )]
    private static partial void LogStampReadFailed(ILogger logger, Exception exception, string? fileId);
}
