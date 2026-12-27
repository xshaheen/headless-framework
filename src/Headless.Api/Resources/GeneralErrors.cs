// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Headless.Primitives;

namespace Headless.Api;

// These three errors use codes that CommonErrorCodes owns, so they carry the localized Headless.Api description
// without declaring a second constant for the same wire code.
public static partial class GeneralErrors
{
    /// <summary>Returns the error for a request that is not authenticated (<see cref="CommonErrorCodes.Unauthenticated"/>).</summary>
    public static ErrorDescriptor Unauthenticated() =>
        new(CommonErrorCodes.Unauthenticated, ApiMessagesText.General.Unauthenticated());

    /// <summary>
    /// Returns the error for a write whose <c>If-Match</c> entity tag no longer matches
    /// (<see cref="CommonErrorCodes.PreconditionFailed"/>).
    /// </summary>
    public static ErrorDescriptor PreconditionFailed() =>
        new(CommonErrorCodes.PreconditionFailed, ApiMessagesText.General.PreconditionFailed());

    /// <summary>Returns the error for a request over its rate limit (<see cref="CommonErrorCodes.RateLimited"/>).</summary>
    public static ErrorDescriptor RateLimited() =>
        new(CommonErrorCodes.RateLimited, ApiMessagesText.General.RateLimited());
}
