// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Applies an endpoint's same-origin requirement or exemption, shared by the <c>RequireSameOrigin()</c> convention and
/// the MVC <c>[RequireSameOrigin]</c> attribute so both answer one request the same way.
/// </summary>
internal static class SameOriginGuard
{
    /// <summary>
    /// Returns whether the request may proceed: the deciding entry of the routed endpoint either exempts it or names
    /// the policy <see cref="SameOriginRequest.IsAllowed"/> applies. <paramref name="fallback"/> decides when the
    /// request has no routed endpoint.
    /// </summary>
    public static bool IsAllowed(HttpContext context, ISameOriginMetadata fallback)
    {
        var deciding = context.GetEndpoint()?.Metadata is { } metadata ? Resolve(metadata) ?? fallback : fallback;

        return deciding is not ISameOriginMetadata requirement
            || SameOriginRequest.IsAllowed(context.Request, requirement.MissingOriginPolicy);
    }

    /// <summary>
    /// The <see cref="ISameOriginMetadata"/> or <see cref="IAllowCrossOriginMetadata"/> entry that decides for an
    /// endpoint, or <see langword="null"/> when it has neither. A declared attribute wins over a convention, and among
    /// the attributes, or among the conventions when no attribute counts, the last one is the most specific: an
    /// action's attribute follows its controller's, and an endpoint's convention follows its group's.
    /// </summary>
    /// <remarks>
    /// MVC lists an action's declared attributes, controller first, then the <see cref="ActionDescriptor"/>, then a
    /// copy of each filter attribute in filter order, then the <c>MapControllers()</c> conventions. Only the entries
    /// before the descriptor are declared attributes; a filter copy after it would otherwise let the controller's
    /// <c>[RequireSameOrigin]</c> outrank an action's non-filter <c>[AllowCrossOrigin]</c>, so everything after it
    /// counts as a convention. A guard attribute counts only on an MVC action, the one place it runs as a filter; an
    /// exempting attribute needs no filter and counts on a Minimal API handler too.
    /// </remarks>
    public static object? Resolve(IReadOnlyList<object> metadata)
    {
        object? attribute = null;
        object? exemptingAttribute = null;
        object? convention = null;
        var isAction = false;

        foreach (var item in metadata)
        {
            if (item is ActionDescriptor)
            {
                isAction = true;
                continue;
            }

            if (item is not (ISameOriginMetadata or IAllowCrossOriginMetadata))
            {
                continue;
            }

            if (isAction || item is not Attribute)
            {
                convention = item;
                continue;
            }

            attribute = item;

            if (item is IAllowCrossOriginMetadata)
            {
                exemptingAttribute = item;
            }
        }

        return (isAction ? attribute : exemptingAttribute) ?? convention;
    }

    /// <summary>The 403 <c>g:cross_origin_request_refused</c> problem a refused request answers with.</summary>
    public static ProblemDetails CreateRefusal(HttpContext context)
    {
        var refused = GeneralMessageDescriber.CrossOriginRequestRefused();

        return context
            .RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Forbidden(refused.Description, refused);
    }

    /// <summary>Writes the refusal as the response.</summary>
    public static Task WriteRefusalAsync(HttpContext context)
    {
        return TenantCatalogRejectionWriter.WriteAsync(context, StatusCodes.Status403Forbidden, CreateRefusal(context));
    }
}
