// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Thrown when a write needs the version the client last read, sent as a strong <c>If-Match</c> entity tag, and the
/// request carried none. The Headless API exception handler answers it with 428 Precondition Required and the
/// <c>g:if_match_required</c> error, the same response <see cref="RequireIfMatchAttribute"/> writes before the
/// handler runs.
/// </summary>
/// <remarks>
/// <see cref="IfMatchContextExtensions.GetRequiredEntityTag(IIfMatchContext)"/> throws it, so an endpoint can read
/// the required version in one call. The message stays in server logs and never reaches the response.
/// </remarks>
[PublicAPI]
public sealed class IfMatchRequiredException : Exception
{
    /// <summary>Initializes a new instance of <see cref="IfMatchRequiredException"/> with the default message.</summary>
    public IfMatchRequiredException()
        : base(_DefaultMessage) { }

    /// <summary>Initializes a new instance of <see cref="IfMatchRequiredException"/> with a custom message.</summary>
    /// <param name="message">A message that describes the missing precondition.</param>
    public IfMatchRequiredException(string message)
        : base(message) { }

    /// <summary>
    /// Initializes a new instance of <see cref="IfMatchRequiredException"/> with a custom message and the exception
    /// that caused it.
    /// </summary>
    /// <param name="message">A message that describes the missing precondition.</param>
    /// <param name="innerException">The exception that caused this exception, or <see langword="null"/>.</param>
    public IfMatchRequiredException(string message, Exception? innerException)
        : base(message, innerException) { }

    private const string _DefaultMessage =
        "The request carried no strong If-Match entity tag, and the operation requires the version the client last read.";
}
