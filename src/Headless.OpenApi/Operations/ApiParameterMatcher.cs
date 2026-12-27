// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Matches an <see cref="ApiParameterDescription"/> to an <see cref="IOpenApiParameter"/> by both wire name and
/// parameter location, so parameters sharing a name across route, query, and header locations never cross-match.
/// </summary>
internal static class ApiParameterMatcher
{
    public static bool Matches(ApiParameterDescription description, IOpenApiParameter parameter)
    {
        if (!string.Equals(description.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (description.Source is null)
        {
            return true;
        }

        if (description.Source == BindingSource.Path)
        {
            return parameter.In == ParameterLocation.Path;
        }

        if (description.Source == BindingSource.Header)
        {
            return parameter.In == ParameterLocation.Header;
        }

        if (description.Source == BindingSource.Query || description.Source == BindingSource.ModelBinding)
        {
            return parameter.In == ParameterLocation.Query;
        }

        if (
            description.Source == BindingSource.Body
            || description.Source == BindingSource.Form
            || description.Source == BindingSource.FormFile
            || description.Source == BindingSource.Services
        )
        {
            return false;
        }

        return true;
    }
}
