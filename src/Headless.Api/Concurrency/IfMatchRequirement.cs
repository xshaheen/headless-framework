// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Picks the <see cref="RequireIfMatchAttribute"/> that governs an endpoint, so the MVC filter, the Minimal API
/// filter, and the OpenAPI document agree on it.
/// </summary>
internal static class IfMatchRequirement
{
    /// <summary>
    /// Returns the last attribute in <paramref name="attributeMetadata"/>, else the one <paramref name="endpointMetadata"/>
    /// reports.
    /// </summary>
    /// <param name="attributeMetadata">
    /// The endpoint's own attributes, least specific first: an MVC action descriptor's metadata lists the controller's
    /// attributes before the action's, and a Minimal API endpoint's metadata lists its groups' before its own. The last
    /// one therefore wins, so an action can opt in to create-only under a stricter controller attribute, and a second
    /// <c>RequireIfMatch(...)</c> call replaces the first.
    /// </param>
    /// <param name="endpointMetadata">
    /// The routed endpoint's metadata. It carries a <c>MapControllers()</c> convention, which an MVC action descriptor
    /// never sees, after the attributes, so it decides only for an action with no attribute of its own; otherwise a
    /// blanket convention would override an action's own <see cref="RequireIfMatchAttribute.AllowCreateOnly"/>.
    /// </param>
    public static RequireIfMatchAttribute? Resolve(
        IList<object> attributeMetadata,
        EndpointMetadataCollection? endpointMetadata
    )
    {
        for (var index = attributeMetadata.Count - 1; index >= 0; index--)
        {
            if (attributeMetadata[index] is RequireIfMatchAttribute requirement)
            {
                return requirement;
            }
        }

        return endpointMetadata?.GetMetadata<RequireIfMatchAttribute>();
    }
}
