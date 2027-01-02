// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Headless.OpenApi;

/// <summary>
/// Describes the members a mapped request takes from the route as path parameters, and leaves out the body of a request
/// whose members are all in the route.
/// </summary>
/// <remarks>
/// ASP.NET Core describes only the handler's parameters, and the handler takes the whole request as its body.
/// </remarks>
internal sealed class RouteBoundMembersDescriptionProvider : IApiDescriptionProvider
{
    // The document generator reads the metadata of every parameter and fails on one without it.
    private readonly EmptyModelMetadataProvider _metadata = new();

    // After the Minimal API provider (-1100), which fills the results in OnProvidersExecuting.
    public int Order => 0;

    public void OnProvidersExecuting(ApiDescriptionProviderContext context)
    {
        foreach (var description in context.Results)
        {
            _RemoveIfMatchMember(description);

            if (
                description.ActionDescriptor.EndpointMetadata?.OfType<RouteBoundMembers>().FirstOrDefault()
                is not { } bound
            )
            {
                continue;
            }

            if (!bound.ReadsBody)
            {
                _RemoveBody(description);
            }

            for (var i = 0; i < bound.Members.Count; i++)
            {
                var member = bound.Members[i];
                var type = Nullable.GetUnderlyingType(member.Property.PropertyType) ?? member.Property.PropertyType;

                description.ParameterDescriptions.Insert(
                    i,
                    new ApiParameterDescription
                    {
                        Name = member.RouteName,
                        Type = type,
                        ModelMetadata = _metadata.GetMetadataForType(type),
                        Source = BindingSource.Path,
                        IsRequired = true,
                    }
                );
            }
        }
    }

    public void OnProvidersExecuted(ApiDescriptionProviderContext context) { }

    // ASP.NET Core describes the member as a query parameter, but only the header fills it.
    private static void _RemoveIfMatchMember(ApiDescription description)
    {
        if (description.ActionDescriptor.EndpointMetadata?.OfType<IfMatchMember>().LastOrDefault() is not { } version)
        {
            return;
        }

        var parameter = description.ParameterDescriptions.FirstOrDefault(x =>
            x.Source == BindingSource.Query && string.Equals(x.Name, version.Name, StringComparison.OrdinalIgnoreCase)
        );

        if (parameter is not null)
        {
            description.ParameterDescriptions.Remove(parameter);
        }
    }

    private static void _RemoveBody(ApiDescription description)
    {
        description.SupportedRequestFormats.Clear();

        foreach (
            var body in description.ParameterDescriptions.Where(static x => x.Source == BindingSource.Body).ToArray()
        )
        {
            description.ParameterDescriptions.Remove(body);
        }
    }
}
