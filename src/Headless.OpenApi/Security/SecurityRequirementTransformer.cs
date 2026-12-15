// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds a security requirement per accepted scheme to every operation that requires an authenticated user.
/// </summary>
/// <remarks>
/// Each scheme is a separate requirement, so a client may satisfy any one of them. The accepted schemes are those
/// <see cref="HeadlessOpenApiOptions.SecuritySchemeSelector"/> returns, else the published credentials for
/// the authentication schemes of the combined policy. The roles named
/// by <c>[Authorize(Roles = ...)]</c> become the requirement's scopes, which OpenAPI 3.1 allows for any scheme type.
/// </remarks>
internal sealed class SecurityRequirementTransformer : IOpenApiOperationTransformer
{
    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var description = context.Description;

        if (EndpointAuthorization.GetPolicy(operation) is not { } policy)
        {
            return;
        }

        var options = context.ApplicationServices.GetRequiredService<IOptions<HeadlessOpenApiOptions>>().Value;
        var catalog = await SecuritySchemeCatalog.GetAsync(context.ApplicationServices).ConfigureAwait(false);
        var accepted =
            options.SecuritySchemeSelector?.Invoke(_WithPolicy(description, policy))
            ?? catalog.GetNames(policy.AuthenticationSchemes);
        var roles = EndpointAuthorization.GetRoles(description);
        var document = context.Document;

        foreach (var name in accepted.Distinct(StringComparer.Ordinal))
        {
            if (!catalog.Schemes.ContainsKey(name))
            {
                throw new InvalidOperationException(
                    $"The security scheme selector returned '{name}' for '{description.RelativePath}', but no security scheme with that name is registered."
                );
            }

            // Only the reference: SecuritySchemesTransformer registers every scheme before the document is written.
            (operation.Security ??= []).Add(
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(name, document)] = [.. roles] }
            );
        }
    }

    private static ApiDescription _WithPolicy(ApiDescription description, AuthorizationPolicy policy)
    {
        // Selectors can run concurrently for the same API description under different policy providers.
        var copy = new ApiDescription
        {
            ActionDescriptor = description.ActionDescriptor,
            GroupName = description.GroupName,
            HttpMethod = description.HttpMethod,
            RelativePath = description.RelativePath,
        };
        copy.ParameterDescriptions.AddRange(description.ParameterDescriptions);
        copy.SupportedRequestFormats.AddRange(description.SupportedRequestFormats);
        copy.SupportedResponseTypes.AddRange(description.SupportedResponseTypes);
        copy.Properties.AddRange(description.Properties);
        copy.SetProperty(policy);
        return copy;
    }
}
