// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Documents a member a mapped request takes from the route where the client sends it: its comment and validation rules
/// go on the path parameter, and the body schema leaves it out. Also requires the JSON body of a mapped request.
/// </summary>
internal sealed class RouteBoundMembersTransformer : IOpenApiOperationTransformer, IOpenApiSchemaTransformer
{
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (
            context.Description.ActionDescriptor.EndpointMetadata.OfType<RouteBoundMembers>().FirstOrDefault()
            is not { } bound
        )
        {
            return Task.CompletedTask;
        }

        if (bound.ReadsBody)
        {
            _RequireBody(operation);
        }

        if (bound.Members.Count == 0)
        {
            return Task.CompletedTask;
        }

        var services = context.ApplicationServices;
        var logger = (ILogger?)services.GetService<ILoggerFactory>()?.CreateLogger<RouteBoundMembersTransformer>()
            ?? NullLogger.Instance;
        var validator = services.GetFluentValidator(bound.RequestType, logger);

        foreach (var member in bound.Members)
        {
            var parameter = operation
                .Parameters?.OfType<OpenApiParameter>()
                .FirstOrDefault(x =>
                    x.In is ParameterLocation.Path
                    && string.Equals(x.Name, member.RouteName, StringComparison.OrdinalIgnoreCase)
                );

            if (parameter is null)
            {
                continue;
            }

            if (string.IsNullOrEmpty(parameter.Description) && member.Property.AttributeProvider is MemberInfo declared)
            {
                parameter.Description = XmlDocumentation.Summary(declared);
            }

            if (validator is not null && parameter.Schema is OpenApiSchema schema)
            {
                new FluentValidationSchemaTransformer.RuleApplier(services, logger).ApplyToParameter(
                    schema,
                    bound.RequestType,
                    member.MemberName,
                    validator
                );
            }
        }

        return Task.CompletedTask;
    }

    // The handler takes a nullable body only to answer a missing or null one with a problem, so neither is part of the
    // contract.
    private static void _RequireBody(OpenApiOperation operation)
    {
        if (operation.RequestBody is not OpenApiRequestBody body)
        {
            return;
        }

        body.Required = true;

        foreach (var media in body.Content?.Values.OfType<OpenApiMediaType>() ?? [])
        {
            if (media.Schema is not OpenApiSchema schema)
            {
                continue;
            }

            if (
                schema.OneOf is { Count: 2 } alternatives
                && alternatives.Any(static x => x is OpenApiSchema { Type: JsonSchemaType.Null })
            )
            {
                media.Schema = alternatives.First(static x => x is not OpenApiSchema { Type: JsonSchemaType.Null });
            }
            else if (schema.Type is { } type && type.HasFlag(JsonSchemaType.Null))
            {
                schema.Type = type & ~JsonSchemaType.Null;
            }
        }
    }

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (
            schema.Properties is not { Count: > 0 } properties
            || context.ApplicationServices.GetService<EndpointDataSource>() is not { } endpoints
        )
        {
            return Task.CompletedTask;
        }

        foreach (var name in _NamesNoBodyReads(context.JsonTypeInfo.Type, endpoints))
        {
            properties.Remove(name);
            schema.Required?.Remove(name);
        }

        return Task.CompletedTask;
    }

    // Every endpoint that reads the type shares its schema, so a member leaves it only when all of them take it from the
    // route or If-Match.
    private static HashSet<string> _NamesNoBodyReads(Type type, EndpointDataSource endpoints)
    {
        HashSet<string>? names = null;

        foreach (var endpoint in endpoints.Endpoints)
        {
            if (endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType != type)
            {
                continue;
            }

            var members = endpoint.Metadata.GetMetadata<RouteBoundMembers>();
            var bound = members?.Members.Select(static x => x.Property.Name) ?? [];

            if (members?.Version is { } version)
            {
                bound = bound.Append(version.Name);
            }

            if (names is null)
            {
                names = bound.ToHashSet(StringComparer.Ordinal);
            }
            else
            {
                names.IntersectWith(bound);
            }
        }

        return names ?? [];
    }
}
