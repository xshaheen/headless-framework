// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Provides the strong entity tag supplied through <c>If-Match</c> for the current request.</summary>
/// <remarks>
/// To read a tag the operation cannot proceed without, call
/// <see cref="IfMatchContextExtensions.GetRequiredEntityTag(IIfMatchContext)"/>.
/// </remarks>
[PublicAPI]
public interface IIfMatchContext
{
    /// <summary>Gets the supplied entity tag, or <see langword="null"/> when no precondition was required.</summary>
    EntityTag? EntityTag { get; }

    /// <summary>Gets whether the current request supplied a valid strong entity tag.</summary>
    bool HasValue { get; }

    /// <summary>
    /// Gets whether the request asked to create the resource only when none exists, by sending
    /// <c>If-None-Match: *</c> to an endpoint whose <see cref="RequireIfMatchAttribute.AllowCreateOnly"/> is set.
    /// </summary>
    /// <remarks>
    /// A create-only request carries no <see cref="EntityTag"/>. When it is <see langword="true"/> and the resource
    /// already exists, refuse the write instead of replacing the resource.
    /// </remarks>
    bool IsCreateOnly => false;
}
