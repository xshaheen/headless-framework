// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Api;

/// <summary>Extension methods for <see cref="IList{FilterDescriptor}"/>.</summary>
public static class FilterDescriptorExtensions
{
    /// <summary>
    /// Collects all <see cref="IAuthorizationRequirement"/> instances from the effective authorization
    /// policy for a given action's filter pipeline. Returns an empty list whenever any
    /// <see cref="IAllowAnonymousFilter"/> is present in the pipeline, matching ASP.NET Core's
    /// <c>AuthorizeFilter.HasAllowAnonymous</c> behavior.
    /// </summary>
    /// <param name="mvcFilterDescriptors">The filter descriptors for the action, ordered by scope.</param>
    /// <returns>
    /// Requirements from all <see cref="AuthorizeFilter"/>s on the action, or an empty list when the
    /// action allows anonymous access or has no authorization filters.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="mvcFilterDescriptors"/> is <see langword="null"/>.
    /// </exception>
    public static IReadOnlyList<IAuthorizationRequirement> GetPolicyRequirements(
        this IList<FilterDescriptor> mvcFilterDescriptors
    )
    {
        Argument.IsNotNull(mvcFilterDescriptors);

        for (var i = 0; i < mvcFilterDescriptors.Count; i++)
        {
            if (mvcFilterDescriptors[i].Filter is IAllowAnonymousFilter)
            {
                return [];
            }
        }

        var policyRequirements = new List<IAuthorizationRequirement>();

        for (var i = mvcFilterDescriptors.Count - 1; i >= 0; --i)
        {
            if (mvcFilterDescriptors[i].Filter is AuthorizeFilter { Policy: not null } authorizeFilter)
            {
                policyRequirements.AddRange(authorizeFilter.Policy.Requirements);
            }
        }

        return policyRequirements;
    }
}
