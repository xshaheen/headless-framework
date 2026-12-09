// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Endpoint metadata that marks an endpoint as accepting only same-origin requests. The <c>RequireSameOrigin()</c>
/// endpoint convention in <c>Headless.Api</c> and the <c>[RequireSameOrigin]</c> attribute in <c>Headless.Api.Mvc</c>
/// add it.
/// </summary>
/// <remarks>
/// When an endpoint carries several, or an <see cref="IAllowCrossOriginMetadata"/> beside it, an attribute declared on
/// the MVC action or its controller wins over a convention. Among MVC attributes the nearest declaration wins (an
/// action over its controller, a derived controller over its base), and among conventions the last one added wins (an
/// endpoint's over its group's). A guard attribute counts only on an MVC action, where MVC runs it as a filter: on a
/// Minimal API handler it neither guards nor changes a convention's policy.
/// </remarks>
public interface ISameOriginMetadata
{
    /// <summary>Gets how the endpoint answers a request that carries neither <c>Origin</c> nor <c>Sec-Fetch-Site</c>.</summary>
    MissingOriginPolicy MissingOriginPolicy { get; }
}
