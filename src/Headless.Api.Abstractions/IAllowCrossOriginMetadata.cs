// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Endpoint metadata that exempts an endpoint from a surrounding same-origin guard, so a request from any origin
/// reaches it. The <c>AllowCrossOrigin()</c> endpoint convention in <c>Headless.Api</c> and
/// <see cref="AllowCrossOriginAttribute"/> add it.
/// </summary>
/// <remarks>
/// It competes with <see cref="ISameOriginMetadata"/> by the same order: a declared attribute wins over a convention,
/// and among attributes, or among conventions, the last one added, the most specific, wins. It changes nothing about
/// CORS.
/// </remarks>
[PublicAPI]
public interface IAllowCrossOriginMetadata;
