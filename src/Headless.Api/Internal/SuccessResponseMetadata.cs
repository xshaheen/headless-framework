// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;

namespace Headless.Api;

/// <summary>
/// The success response an endpoint that returns a <see cref="Result"/> or a <see cref="Result{T}"/> publishes, shared by the
/// Minimal API and MVC result types.
/// </summary>
/// <remarks>
/// Error responses are not published here: Headless.OpenApi documents the problem responses on every operation, so an
/// endpoint that returns a <c>Result&lt;T&gt;</c> and one that returns a plain value and throws document the same errors.
/// </remarks>
internal static class SuccessResponseMetadata
{
    // A bodyless response is typeof(void), as the native NoContent result declares it: MVC's API Explorer drops a
    // response type whose Type is null.
    public static void PopulateBodyless(EndpointBuilder builder, int successStatusCode)
    {
        builder.Metadata.Add(new ProducesResponseTypeMetadata(successStatusCode, typeof(void), []));
    }

    public static void Populate(EndpointBuilder builder, int successStatusCode, Type valueType)
    {
        builder.Metadata.Add(new ProducesResponseTypeMetadata(successStatusCode, valueType, ["application/json"]));
    }
}
