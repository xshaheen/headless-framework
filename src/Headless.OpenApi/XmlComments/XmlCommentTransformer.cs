// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds XML documentation comments to the document: a type's summary to its schema, a property's summary (or a
/// positional record's <c>param</c>) to the property, the <c>example</c> of either to its schema, and an action's
/// summary, remarks, and parameter comments to its operation.
/// </summary>
/// <remarks>
/// It reads <see cref="XmlDocumentation"/>, so it needs <c>GenerateDocumentationFile</c> in the project that declares
/// the type or action. It only fills what is still empty, so a description from an attribute, from the native
/// XML-comment generator, or from another transformer wins.
/// </remarks>
internal sealed class XmlCommentTransformer : IOpenApiSchemaTransformer, IOpenApiOperationTransformer
{
    // The generator's metadata keys: a schema with a schema id moves into components and its property gets a $ref,
    // which takes its description from the ref-description entry.
    private const string _SchemaIdKey = "x-schema-id";
    private const string _RefDescriptionKey = "x-ref-description";
    private const string _RefExampleKey = "x-ref-example";

    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var member = context.JsonPropertyInfo?.AttributeProvider as MemberInfo;
        var propertySummary = member is null ? null : XmlDocumentation.Summary(member);

        if (_IsComponent(schema))
        {
            // Every property that refers to the component shares its schema, and the generator keeps whichever
            // instance it met first, so each instance carries the type's summary and the property's own comment goes
            // on its reference.
            if (!string.IsNullOrEmpty(propertySummary))
            {
                schema.Metadata!.TryAdd(_RefDescriptionKey, propertySummary);
            }

            _DescribeType(schema, context.JsonTypeInfo.Type);
        }
        else if (!string.IsNullOrEmpty(propertySummary))
        {
            if (string.IsNullOrEmpty(schema.Description))
            {
                schema.Description = propertySummary;
            }
        }
        else if (context.JsonPropertyInfo is null)
        {
            _DescribeType(schema, context.JsonTypeInfo.Type);
        }

        _AddExample(schema, context.JsonTypeInfo.Type, member);

        return Task.CompletedTask;
    }

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var method = context.Description.ActionDescriptor is ControllerActionDescriptor action
            ? action.MethodInfo
            : context.Description.ActionDescriptor.EndpointMetadata.OfType<MethodInfo>().FirstOrDefault();

        if (method is null)
        {
            return Task.CompletedTask;
        }

        operation.Summary ??= XmlDocumentation.Summary(method);
        operation.Description ??= XmlDocumentation.Remarks(method);

        foreach (var parameter in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
        {
            if (!string.IsNullOrEmpty(parameter.Description) || parameter.Name is null)
            {
                continue;
            }

            // Resolve the C# parameter name from API Explorer first so renamed parameters ([FromQuery(Name = ...)],
            // [FromHeader(Name = ...)], [FromRoute(Name = ...)]) still match their XML <param> documentation.
            var matched = context.Description.ParameterDescriptions.FirstOrDefault(x =>
                ApiParameterMatcher.Matches(x, parameter)
            );

            string? name;

            if (matched is not null)
            {
                // Complex-model properties expanded from [FromQuery] or [AsParameters] are not direct method
                // parameters; never stamp a container's or an unrelated route parameter's <param> comment onto them.
                if (matched.ModelMetadata?.MetadataKind == ModelMetadataKind.Property)
                {
                    continue;
                }

                name =
                    matched.ParameterDescriptor
                        is IParameterInfoParameterDescriptor
                        {
                            ParameterInfo: { Member: var member, Name: { } csharpName }
                        }
                    && member == method
                        ? csharpName
                        : null;
            }
            else
            {
                name = method
                    .GetParameters()
                    .FirstOrDefault(x => string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
                    ?.Name;
            }

            if (name is not null)
            {
                parameter.Description = XmlDocumentation.Parameter(method, name);
            }
        }

        return Task.CompletedTask;
    }

    private static bool _IsComponent(OpenApiSchema schema)
    {
        return schema.Metadata?.TryGetValue(_SchemaIdKey, out var id) == true && id is string { Length: > 0 };
    }

    private static void _DescribeType(OpenApiSchema schema, Type type)
    {
        if (string.IsNullOrEmpty(schema.Description) && !_IsWireValueWrapper(type))
        {
            schema.Description = XmlDocumentation.Summary(type);
        }
    }

    private static void _AddExample(OpenApiSchema schema, Type type, MemberInfo? member)
    {
        var typeExample = _ParseExample(schema, XmlDocumentation.Example(type));
        var propertyExample = member is null ? null : _ParseExample(schema, XmlDocumentation.Example(member));

        if (_IsComponent(schema) && propertyExample is not null)
        {
            // As with the descriptions, the shared component keeps the type's example.
            schema.Metadata!.TryAdd(_RefExampleKey, propertyExample);
            propertyExample = null;
        }

        if (schema.Examples is not { Count: > 0 } && (propertyExample ?? typeExample) is { } example)
        {
            schema.Examples = [example];
        }
    }

    // Text that is no value of the schema's type is prose, C# code, or a mistake, which the document must not publish.
    private static JsonNode? _ParseExample(OpenApiSchema schema, string? text)
    {
        // JsonNode has no node for null, and nullability is already in the schema.
        if (text is null or "null")
        {
            return null;
        }

        // A number that may be read from a string is still integer|string here, and its example is a number.
        var type = schema.Type & ~JsonSchemaType.Null;

        try
        {
            if (JsonNode.Parse(text) is { } value && (type is null || (type & _SchemaTypes(value)) != 0))
            {
                return value;
            }
        }
#pragma warning disable ERP022 // Deliberate: text that is not JSON falls through to the string case below.
        catch (JsonException) { }
#pragma warning restore ERP022

        // Plain text, 01234, and 42 are strings on a string schema. The schema of a string enum has no type.
        return type is JsonSchemaType.String || (type is null && schema.Enum is { Count: > 0 })
            ? JsonValue.Create(text)
            : null;
    }

    private static JsonSchemaType _SchemaTypes(JsonNode value) =>
        value.GetValueKind() switch
        {
            JsonValueKind.Object => JsonSchemaType.Object,
            JsonValueKind.Array => JsonSchemaType.Array,
            JsonValueKind.String => JsonSchemaType.String,
            JsonValueKind.Number => JsonSchemaType.Integer | JsonSchemaType.Number,
            _ => JsonSchemaType.Boolean,
        };

    // A primitive is sent as its underlying value, so its type comment describes a .NET wrapper a client never sees.
    private static bool _IsWireValueWrapper(Type type) => PrimitiveSchemaTransformer.IsPrimitive(type);
}
