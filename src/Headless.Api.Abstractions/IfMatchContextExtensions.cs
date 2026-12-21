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

    /// <summary>
    /// Returns the unsigned 32-bit version the request sent in <c>If-Match</c>, such as PostgreSQL's <c>xmin</c>, or
    /// throws when it sent no tag or a tag that does not decode as one.
    /// </summary>
    /// <remarks>
    /// Use it in place of <c>GetRequiredEntityTag().TryGetUInt32(out var version)</c> and a hand-written failure branch:
    /// a missing tag answers 428 <c>g:if_match_required</c>, and a tag that <see cref="EntityTag.TryGetUInt32"/> cannot
    /// decode answers 400 <c>g:if_match_invalid</c>, the response an
    /// <c>EntityTagConcurrencyOptions.IfMatchValidator</c> rejection writes. Pair it with tags written by
    /// <see cref="EntityTag.FromUInt32(uint)"/>. The same endpoint rules as
    /// <see cref="GetRequiredEntityTag(IIfMatchContext)"/> apply.
    /// </remarks>
    /// <param name="context">The current request's <c>If-Match</c> context.</param>
    /// <returns>The version the supplied strong entity tag encodes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="IfMatchRequiredException">The request supplied no strong <c>If-Match</c> entity tag.</exception>
    /// <exception cref="IfMatchInvalidException">The supplied entity tag does not encode an unsigned 32-bit version.</exception>
    public static uint GetRequiredUInt32(this IIfMatchContext context)
    {
        return context.GetRequiredEntityTag().TryGetUInt32(out var version)
            ? version
            : throw new IfMatchInvalidException();
    }
}
