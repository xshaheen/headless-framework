// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Tus.Internal;

/// <summary>
/// A store that can run out of room and wants to refuse an upload before it is created, with
/// <c>507 Insufficient Storage</c> instead of the <c>400</c> tusdotnet answers every store exception with.
/// </summary>
/// <remarks>
/// The endpoint asks after its own rules and the application's validators accepted the creating request, and before
/// the store creates anything. A store that answers with room keeps the reservation for the request that asked and
/// drops it once that request has created its upload, or has ended without creating one.
/// </remarks>
internal interface ITusCapacityStore
{
    /// <summary>Reserves room for an upload of <paramref name="bytes"/> bytes, or says why there is none.</summary>
    /// <param name="context">The creating request. The reservation lives no longer than it.</param>
    /// <param name="bytes">
    /// The upload's declared length, or the endpoint's maximum size when the client defers the length.
    /// </param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>
    /// <see langword="null"/> when the room is reserved, or the refusal message the client receives.
    /// </returns>
    ValueTask<string?> ReserveCapacityAsync(HttpContext context, long bytes, CancellationToken cancellationToken);
}
