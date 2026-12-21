// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Thrown when the request's strong <c>If-Match</c> entity tag does not carry the representation the operation reads,
/// such as a tag that does not decode as the numeric version the write needs. The Headless API exception handler
/// answers it with 400 Bad Request and the <c>g:if_match_invalid</c> error, the same response the If-Match check writes
/// before the handler runs when <c>EntityTagConcurrencyOptions.IfMatchValidator</c> rejects a tag.
/// </summary>
/// <remarks>
/// <see cref="IfMatchContextExtensions.GetRequiredUInt32(IIfMatchContext)"/> throws it. The message stays in server
/// logs and never reaches the response.
/// </remarks>
[PublicAPI]
public sealed class IfMatchInvalidException : Exception
{
    /// <summary>Initializes a new instance of <see cref="IfMatchInvalidException"/> with the default message.</summary>
    public IfMatchInvalidException()
        : base(_DefaultMessage) { }

    /// <summary>Initializes a new instance of <see cref="IfMatchInvalidException"/> with a custom message.</summary>
    /// <param name="message">A message that describes why the entity tag is invalid.</param>
    public IfMatchInvalidException(string message)
        : base(message) { }

    /// <summary>
    /// Initializes a new instance of <see cref="IfMatchInvalidException"/> with a custom message and the exception that
    /// caused it.
    /// </summary>
    /// <param name="message">A message that describes why the entity tag is invalid.</param>
    /// <param name="innerException">The exception that caused this exception, or <see langword="null"/>.</param>
    public IfMatchInvalidException(string message, Exception? innerException)
        : base(message, innerException) { }

    private const string _DefaultMessage =
        "The request's If-Match entity tag does not carry the representation version the operation reads.";
}
