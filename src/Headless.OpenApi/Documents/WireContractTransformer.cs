// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Headless.Api;
using Headless.Primitives;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Publishes the wire contract of the running application at the document root: <c>x-headless-error-codes</c>,
/// <c>x-headless-message-codes</c> (when generated message catalogs are present), and <c>x-headless-headers</c>.
/// </summary>
/// <remarks>
/// Reads generated resource catalogs registered via <see cref="ResourceCatalogAttribute"/> from the application's
/// assemblies, Headless packages, and <see cref="HeadlessOpenApiOptions.ErrorCodeAssemblies"/>, plus public
/// <c>*ErrorCodes</c> classes from the application's own assemblies, endpoint assemblies, and
/// <see cref="HeadlessOpenApiOptions.ErrorCodeAssemblies"/>. Discovery follows the host's static dependency graph so
/// third-party packages are excluded and the tables do not change with runtime assembly load order. Any error code
/// declared on an endpoint via <see cref="ProducesErrorCodeAttribute"/> or <see cref="HttpContractMetadata"/> also
/// joins <c>x-headless-error-codes</c> so every code an operation lists in <c>x-headless-problem-codes</c> appears in
/// the document catalog. Generated error catalog entries also publish their declared JSON "params" schema (using
/// the application's <see cref="JsonSerializerOptions"/>) and optional "description" (also published on generated
/// message codes); hand-written <c>*ErrorCodes</c> classes and endpoint-only codes omit those members.
/// </remarks>
internal sealed class WireContractTransformer : IOpenApiDocumentTransformer
{
    private const string _IntegerPattern = @"^-?(?:0|[1-9]\d*)$";
    private const string _DecimalPattern = @"^-?(?:0|[1-9]\d*)(?:\.\d+)?$";
    private const string _FloatPattern = @"^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$";

    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var options = context.ApplicationServices.GetRequiredService<IOptions<HeadlessOpenApiOptions>>().Value;
        var jsonOptions = context.ApplicationServices.GetService<IOptions<JsonOptions>>()?.Value.SerializerOptions
            ?? JsonSerializerOptions.Web;
        var (catalogAssemblies, errorCodeClassAssemblies) = WireContractAssemblyDiscovery.Discover(
            context.ApplicationServices,
            context.DescriptionGroups,
            options.ErrorCodeAssemblies
        );

        var errorCodes = HeadlessWireContract.ReadErrorCodes(catalogAssemblies, errorCodeClassAssemblies);
        var declaredCodes = context
            .DescriptionGroups.SelectMany(group => group.Items)
            .SelectMany(description =>
            {
                var metadata = description.GetEndpointMetadata();

                return metadata
                    .OfType<ProducesErrorCodeAttribute>()
                    .Select(attribute => attribute.Code)
                    .Concat(
                        metadata
                            .OfType<HttpContractMetadata>()
                            .SelectMany(contract => contract.Responses)
                            .SelectMany(response => response.ErrorCodes)
                    );
            })
            .Distinct(StringComparer.Ordinal);

        var mergedErrorCodes = _MergeDeclaredCodes(errorCodes, declaredCodes);
        var messageCodes = HeadlessWireContract.ReadMessageCodes(catalogAssemblies);

        var extensions = document.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);

        extensions[ClientSemanticExtensions.ErrorCodes] = new JsonNodeExtension(
            BuildErrorCodes(mergedErrorCodes, jsonOptions)
        );

        if (messageCodes.Count > 0)
        {
            extensions[ClientSemanticExtensions.MessageCodes] = new JsonNodeExtension(BuildMessageCodes(messageCodes));
        }

        extensions[ClientSemanticExtensions.Headers] = new JsonNodeExtension(
            _Headers(HeadlessWireContract.ReadHeaders())
        );

        return Task.CompletedTask;
    }

    private static IReadOnlyList<WireErrorCode> _MergeDeclaredCodes(
        IReadOnlyList<WireErrorCode> discovered,
        IEnumerable<string> declaredCodes
    )
    {
        var byCode = discovered.ToDictionary(entry => entry.Code, StringComparer.Ordinal);
        var added = false;

        foreach (var code in declaredCodes)
        {
            if (byCode.TryAdd(code, new WireErrorCode(code, [])))
            {
                added = true;
            }
        }

        return added ? [.. byCode.Values.OrderBy(entry => entry.Code, StringComparer.Ordinal)] : discovered;
    }

    internal static JsonArray BuildErrorCodes(IReadOnlyList<WireErrorCode> codes, JsonSerializerOptions jsonOptions)
    {
        var table = new JsonArray();
        var paramsNumberHandling = _GetParamsNumberHandling(jsonOptions);

        foreach (var code in codes)
        {
            var row = new JsonObject { ["code"] = code.Code, ["constants"] = _Constants(code.Constants) };

            if (code.Description is not null)
            {
                row["description"] = code.Description;
            }

            if (code.Params is not null)
            {
                row["params"] = _ParamsSchema(code.Params, jsonOptions, paramsNumberHandling);
            }

            table.Add(row);
        }

        return table;
    }

    private static JsonObject _ParamsSchema(
        IReadOnlyList<ResourceCatalogParam> parameters,
        JsonSerializerOptions jsonOptions,
        JsonNumberHandling paramsNumberHandling
    )
    {
        var properties = new JsonObject();
        JsonArray? required = null;

        foreach (var parameter in parameters)
        {
            var wireName = jsonOptions.DictionaryKeyPolicy?.ConvertName(parameter.Name) ?? parameter.Name;
            properties[wireName] = _ParamPropertySchema(parameter, jsonOptions, paramsNumberHandling);

            // Non-scalar "any" values can be omitted by validation filters, so only typed non-nullable params are required.
            if (!parameter.IsNullable && parameter.Type != ResourceCatalogParamType.Any)
            {
                required ??= [];
                required.Add(wireName);
            }
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };

        if (required is not null)
        {
            schema["required"] = required;
        }

        // Extra values added at runtime through Error.WithParam(...) stay allowed alongside declared params.
        schema["additionalProperties"] = true;

        return schema;
    }

    private static JsonObject _ParamPropertySchema(
        ResourceCatalogParam parameter,
        JsonSerializerOptions jsonOptions,
        JsonNumberHandling paramsNumberHandling
    )
    {
        var clrType = _ClrType(parameter.Type);
        if (clrType is null || _HasCustomConverter(jsonOptions, clrType, parameter.IsNullable))
        {
            return [];
        }

        return parameter.Type switch
        {
            ResourceCatalogParamType.String => _ScalarSchema("string", format: null, parameter.IsNullable),
            ResourceCatalogParamType.Bool => _ScalarSchema("boolean", format: null, parameter.IsNullable),
            ResourceCatalogParamType.Int => _NumberSchema(
                "integer",
                "int32",
                _IntegerPattern,
                isFloatingPoint: false,
                parameter.IsNullable,
                paramsNumberHandling
            ),
            ResourceCatalogParamType.Long => _NumberSchema(
                "integer",
                "int64",
                _IntegerPattern,
                isFloatingPoint: false,
                parameter.IsNullable,
                paramsNumberHandling
            ),
            ResourceCatalogParamType.Decimal => _NumberSchema(
                "number",
                "decimal",
                _DecimalPattern,
                isFloatingPoint: false,
                parameter.IsNullable,
                paramsNumberHandling
            ),
            ResourceCatalogParamType.Double => _NumberSchema(
                "number",
                "double",
                _FloatPattern,
                isFloatingPoint: true,
                parameter.IsNullable,
                paramsNumberHandling
            ),
            ResourceCatalogParamType.Guid => _ScalarSchema("string", "uuid", parameter.IsNullable),
            ResourceCatalogParamType.DateOnly => _ScalarSchema("string", "date", parameter.IsNullable),
            ResourceCatalogParamType.DateTimeOffset => _ScalarSchema("string", "date-time", parameter.IsNullable),
            ResourceCatalogParamType.TimeSpan => _ScalarSchema("string", "time-span", parameter.IsNullable),
            _ => [],
        };
    }

    private static Type? _ClrType(ResourceCatalogParamType paramType) =>
        paramType switch
        {
            ResourceCatalogParamType.String => typeof(string),
            ResourceCatalogParamType.Bool => typeof(bool),
            ResourceCatalogParamType.Int => typeof(int),
            ResourceCatalogParamType.Long => typeof(long),
            ResourceCatalogParamType.Decimal => typeof(decimal),
            ResourceCatalogParamType.Double => typeof(double),
            ResourceCatalogParamType.Guid => typeof(Guid),
            ResourceCatalogParamType.DateOnly => typeof(DateOnly),
            ResourceCatalogParamType.DateTimeOffset => typeof(DateTimeOffset),
            ResourceCatalogParamType.TimeSpan => typeof(TimeSpan),
            _ => null,
        };

    private static JsonObject _ScalarSchema(string jsonType, string? format, bool isNullable)
    {
        var schema = new JsonObject
        {
            ["type"] = isNullable ? new JsonArray(jsonType, "null") : JsonValue.Create(jsonType),
        };

        if (format is not null)
        {
            schema["format"] = format;
        }

        return schema;
    }

    private static JsonObject _NumberSchema(
        string jsonType,
        string format,
        string pattern,
        bool isFloatingPoint,
        bool isNullable,
        JsonNumberHandling handling
    )
    {
        var writeAsString = handling.HasFlag(JsonNumberHandling.WriteAsString);
        var allowNamedFloats = isFloatingPoint && handling.HasFlag(JsonNumberHandling.AllowNamedFloatingPointLiterals);
        var allowString = writeAsString || allowNamedFloats;

        JsonNode typeNode;
        if (allowString || isNullable)
        {
            var types = new JsonArray { jsonType };
            if (allowString)
            {
                types.Add("string");
            }

            if (isNullable)
            {
                types.Add("null");
            }

            typeNode = types;
        }
        else
        {
            typeNode = JsonValue.Create(jsonType)!;
        }

        var schema = new JsonObject { ["type"] = typeNode, ["format"] = format };

        // Emit the digits pattern only when every string value must be numeric; named float literals ("NaN", "Infinity") do not match it.
        if (writeAsString && !allowNamedFloats)
        {
            schema["pattern"] = pattern;
        }

        return schema;
    }

    // ProblemDetailsError.Params is IReadOnlyDictionary<string, object?>, so System.Text.Json resolves number handling
    // from the Params property, ProblemDetailsError, the dictionary type, and then the options (never the boxed scalar's type info).
    private static JsonNumberHandling _GetParamsNumberHandling(JsonSerializerOptions options)
    {
        if (options.TypeInfoResolver is null)
        {
            return options.NumberHandling;
        }

        if (options.TryGetTypeInfo(typeof(ProblemDetailsError), out var errorTypeInfo))
        {
            var paramsProperty = errorTypeInfo.Properties.FirstOrDefault(p =>
                p.PropertyType == typeof(IReadOnlyDictionary<string, object?>)
            );

            if (paramsProperty?.NumberHandling is { } propertyHandling)
            {
                return propertyHandling;
            }

            if (errorTypeInfo.NumberHandling is { } errorTypeHandling)
            {
                return errorTypeHandling;
            }
        }

        if (
            options.TryGetTypeInfo(typeof(IReadOnlyDictionary<string, object?>), out var dictTypeInfo)
            && dictTypeInfo.NumberHandling is { } dictHandling
        )
        {
            return dictHandling;
        }

        return options.NumberHandling;
    }

    private static bool _HasCustomConverter(JsonSerializerOptions options, Type clrType, bool isNullable)
    {
        if (_IsCustomConverterForType(options, clrType))
        {
            return true;
        }

        if (isNullable && clrType.IsValueType)
        {
            var nullableType = typeof(Nullable<>).MakeGenericType(clrType);
            if (_IsCustomConverterForType(options, nullableType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsCustomConverterForType(JsonSerializerOptions options, Type type)
    {
        if (options.TypeInfoResolver is not null && options.TryGetTypeInfo(type, out var typeInfo))
        {
            return typeInfo.Converter.GetType().Assembly != typeof(JsonSerializerOptions).Assembly;
        }

        foreach (var converter in options.Converters)
        {
            if (converter.CanConvert(type))
            {
                return converter.GetType().Assembly != typeof(JsonSerializerOptions).Assembly;
            }
        }

        return false;
    }

    internal static JsonArray BuildMessageCodes(IReadOnlyList<WireMessageCode> codes)
    {
        var table = new JsonArray();

        foreach (var code in codes)
        {
            var row = new JsonObject { ["code"] = code.Code, ["constants"] = _Constants(code.Constants) };

            if (code.Description is not null)
            {
                row["description"] = code.Description;
            }

            table.Add(row);
        }

        return table;
    }

    private static JsonArray _Constants(IReadOnlyList<WireCodeConstant> constants)
    {
        var array = new JsonArray();

        foreach (var constant in constants)
        {
            array.Add(
                new JsonObject
                {
                    ["package"] = constant.Package,
                    ["type"] = constant.TypeName,
                    ["group"] = constant.Group,
                    ["name"] = constant.Name,
                }
            );
        }

        return array;
    }

    private static JsonArray _Headers(IReadOnlyList<WireHeader> headers)
    {
        var table = new JsonArray();

        foreach (var header in headers)
        {
            table.Add(
                new JsonObject
                {
                    ["name"] = header.Name,
                    ["package"] = header.Package,
                    ["constant"] = header.Constant,
                }
            );
        }

        return table;
    }
}
