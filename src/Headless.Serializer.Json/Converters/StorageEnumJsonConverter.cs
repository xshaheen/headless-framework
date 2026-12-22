// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Serializer.Converters;

/// <summary>
/// Spells the application's enums by the host's policy and leaves the framework's own as the storage preset writes them,
/// so a stored record that carries a framework enum reads back on a host with another policy.
/// </summary>
[RequiresDynamicCode("JsonStringEnumConverter creates a converter per enum type at run time.")]
internal sealed class StorageEnumJsonConverter(JsonNamingPolicy policy) : JsonConverterFactory
{
    private readonly JsonStringEnumConverter _application = new(policy, allowIntegerValues: false);
    private readonly JsonStringEnumConverter _framework = new(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var inner = EnumNaming.IsFrameworkType(typeToConvert) ? _framework : _application;

        return inner.CreateConverter(typeToConvert, options);
    }
}
