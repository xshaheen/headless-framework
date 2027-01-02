// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Endpoint metadata of a mapped request that takes one member from the <c>If-Match</c> header, so the request is filled
/// from it and the document does not publish the member as a query parameter or a body property.
/// </summary>
/// <param name="Name">The name of the C# member.</param>
/// <param name="Type">The declared type of the member.</param>
internal sealed record IfMatchMember(string Name, Type Type);
