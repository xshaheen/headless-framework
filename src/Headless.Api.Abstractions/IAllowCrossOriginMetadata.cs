// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Endpoint metadata that exempts an endpoint from a surrounding same-origin guard, so a request from any origin
/// reaches it. The <c>AllowCrossOrigin()</c> endpoint convention in <c>Headless.Api</c> and
/// <see cref="AllowCrossOriginAttribute"/> add it.
/// </summary>
/// <remarks>
/// It competes with <see cref="ISameOriginMetadata"/> by the same order: a declared attribute wins over a convention,
/// the nearest declaration wins among MVC attributes (an action over its controller, a derived controller over its
/// base), and the last one added wins among conventions (an endpoint's over its group's). Exempt a group through the
/// <c>AllowCrossOrigin()</c> convention, not an attribute instance added through <c>WithMetadata</c>: MVC ignores such
/// an instance, and on a Minimal API endpoint it counts as declared and outranks the endpoint's own
/// <c>RequireSameOrigin()</c>. It changes nothing about CORS.
/// </remarks>
[PublicAPI]
public interface IAllowCrossOriginMetadata;
