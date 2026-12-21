// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Notifications;

/// <summary>Configuration options for HTTP delivery-status callback endpoints (Minimal API and MVC).</summary>
[PublicAPI]
public sealed class NotificationCallbackEndpointOptions
{
    /// <summary>The default maximum allowed raw webhook body size in bytes (256 KiB).</summary>
    public const int DefaultMaxBodyBytes = 256 * 1024;

    /// <summary>Gets or sets the maximum allowed raw webhook body size in bytes. Defaults to <see cref="DefaultMaxBodyBytes"/> (256 KiB).</summary>
    public int MaxBodyBytes { get; set; } = DefaultMaxBodyBytes;

    /// <summary>Gets or sets the query parameter name inspected for a callback token. Defaults to <c>token</c>.</summary>
    public string TokenQueryParameter { get; set; } = "token";

    /// <summary>Gets or sets the route parameter name inspected for a callback token. Defaults to <c>token</c>.</summary>
    public string TokenRouteParameter { get; set; } = "token";

    /// <summary>Gets or sets the route parameter name used for the channel on parameterized routes. Defaults to <c>channel</c>.</summary>
    public string ChannelRouteParameter { get; set; } = "channel";

    /// <summary>Gets or sets the route parameter name used for the provider on parameterized routes. Defaults to <c>provider</c>.</summary>
    public string ProviderRouteParameter { get; set; } = "provider";

    /// <summary>Gets or sets an optional HTTP header carrying a tenant identifier for provider-message-id correlation.</summary>
    public string? TenantHeaderName { get; set; }

    /// <summary>
    /// Gets or sets the HTTP status code returned when a verified callback does not match any send-ledger row.
    /// Defaults to <see cref="StatusCodes.Status404NotFound"/>; set to <see cref="StatusCodes.Status200OK"/> or
    /// <see cref="StatusCodes.Status202Accepted"/> to prevent provider retries on unknown sends.
    /// </summary>
    public int NotFoundStatusCode { get; set; } = StatusCodes.Status404NotFound;
}
