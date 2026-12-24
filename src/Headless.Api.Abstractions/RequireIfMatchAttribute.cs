// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Marks an endpoint as requiring exactly one strong <c>If-Match</c> entity tag.</summary>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireIfMatchAttribute : Attribute
{
    /// <summary>
    /// Gets or sets whether the endpoint also accepts <c>If-None-Match: *</c> in place of <c>If-Match</c>, as a
    /// precondition that the write creates the resource only when none exists. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// When set, a request with <c>If-None-Match: *</c> and no <c>If-Match</c> reaches the handler with
    /// <see cref="IIfMatchContext.IsCreateOnly"/> set to <see langword="true"/>. Any other <c>If-None-Match</c> value,
    /// or <c>If-None-Match</c> sent beside <c>If-Match</c>, answers 400 <c>g:if_none_match_invalid</c>. A request with
    /// neither header still answers 428 <c>g:if_match_required</c>.
    /// </remarks>
    public bool AllowCreateOnly { get; set; }
}
