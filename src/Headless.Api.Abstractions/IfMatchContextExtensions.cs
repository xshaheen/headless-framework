// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>Reads the <c>If-Match</c> precondition of the current request.</summary>
[PublicAPI]
public static class IfMatchContextExtensions
{
    /// <summary>
    /// Returns the strong entity tag the request sent in <c>If-Match</c>, or throws
    /// <see cref="IfMatchRequiredException"/> when it sent none.
    /// </summary>
    /// <remarks>
    /// Use it in place of <c>ifMatch.EntityTag!</c>: a request without a tag then answers 428
    /// <c>g:if_match_required</c> instead of failing with a <see cref="NullReferenceException"/>. Only the filters that
    /// <see cref="RequireIfMatchAttribute"/> adds fill the context, so call it on such an endpoint: on any other endpoint
    /// it answers 428 for every request, one that sends <c>If-Match</c> included. A create-only request
    /// (<see cref="IIfMatchContext.IsCreateOnly"/>) carries no tag, so check that flag first.
    /// </remarks>
    /// <param name="context">The current request's <c>If-Match</c> context.</param>
    /// <returns>The supplied strong entity tag.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="IfMatchRequiredException">The request supplied no strong <c>If-Match</c> entity tag.</exception>
    public static EntityTag GetRequiredEntityTag(this IIfMatchContext context)
    {
        Argument.IsNotNull(context);

        return context.EntityTag ?? throw new IfMatchRequiredException();
    }
}
