// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization.Metadata;

namespace Headless.Api;

/// <summary>
/// Endpoint metadata of a write that reads its request as one JSON object, so the document can require that body and
/// publish the members the route names as path parameters.
/// </summary>
/// <param name="RequestType">The request the endpoint binds.</param>
/// <param name="ReadsBody">Whether a member is left for the JSON body.</param>
/// <param name="Members">The members the route names, or none.</param>
/// <param name="Version">The member the <c>If-Match</c> header fills, in the JSON contract of the request.</param>
internal sealed record RouteBoundMembers(
    Type RequestType,
    bool ReadsBody,
    IReadOnlyList<RouteBoundMember> Members,
    JsonPropertyInfo? Version = null
);

/// <summary>A member of a request that takes its value from the route.</summary>
/// <param name="RouteName">The name of the route parameter.</param>
/// <param name="MemberName">The name of the C# member.</param>
/// <param name="Property">The member in the JSON contract of the request.</param>
internal sealed record RouteBoundMember(string RouteName, string MemberName, JsonPropertyInfo Property);
