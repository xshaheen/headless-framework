// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Tus.Internal;

/// <summary>
/// What a request says about an <c>Upload-Checksum</c> trailer, for a store that must know which of a chunk's bytes
/// tusdotnet verifies after the append. tusdotnet tells a store about a checksum in the request's header only.
/// </summary>
internal static class TusChecksumTrailer
{
    // The trailer name tusdotnet looks for, compared the way it compares it (ordinal).
    private const string _Name = "Upload-Checksum";

    /// <summary>
    /// Whether the request announced the trailer, which is known before its body is read. Without a request, as when
    /// the store has no <c>IHttpContextAccessor</c>, the answer is <see langword="false"/>.
    /// </summary>
    public static bool IsDeclared([NotNullWhen(true)] HttpRequest? request)
    {
        return request?.GetDeclaredTrailers().Any(static name => string.Equals(name, _Name, StringComparison.Ordinal))
            is true;
    }

    /// <summary>
    /// Whether tusdotnet will call <c>VerifyChecksumAsync</c> for the chunk the request has just carried, against its
    /// trailer. Called after the body is read, when the trailers have arrived.
    /// </summary>
    /// <remarks>
    /// Mirrors tusdotnet's own decision: a declared trailer that arrived with a value is verified; a declared trailer
    /// with no value is verified (as a discard) only when the client disconnected. A request that declares the
    /// trailer and then sends none is never verified, so marking its chunk would leave a finished upload reported
    /// short forever.
    /// </remarks>
    public static bool AwaitsVerification(HttpRequest? request, CancellationToken requestToken)
    {
        if (!IsDeclared(request))
        {
            return false;
        }

        if (
            request.SupportsTrailers()
            && request.CheckTrailersAvailable()
            && !string.IsNullOrEmpty(request.GetTrailer(_Name).FirstOrDefault())
        )
        {
            return true;
        }

        return requestToken.IsCancellationRequested;
    }
}
