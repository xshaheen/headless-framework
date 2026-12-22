// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization.Metadata;
using Headless.Serializer;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>
/// Value converter that serializes/deserializes a property to/from JSON using reflection-based serialization.
/// </summary>
/// <param name="options">
/// Serializer options. The parameterless constructor uses the storage preset, and on a host with an
/// <see cref="EnumNaming"/> a <c>HeadlessDbContext</c> gives that converter the host's spelling; a converter created
/// with options keeps them.
/// </param>
[PublicAPI]
public sealed class JsonValueConverter<TPropertyType>(JsonSerializerOptions options)
    : ValueConverter<TPropertyType, string>(
        value => JsonSerializer.Serialize(value, options),
        text => JsonSerializer.Deserialize<TPropertyType>(text, options)!
    ),
        IStorageJsonValueConverter
{
    /// <summary>Creates a converter that serializes with the storage preset.</summary>
    public JsonValueConverter()
        : this(JsonConstants.DefaultStorageJsonOptions) { }

    ValueConverter? IStorageJsonValueConverter.WithEnumNaming(EnumNaming naming) =>
        ReferenceEquals(options, JsonConstants.DefaultStorageJsonOptions)
            ? new JsonValueConverter<TPropertyType>(naming.StorageJsonOptions)
            : null;
}

/// <summary>A converter that writes the storage preset's JSON and can write it with a host's enum naming instead.</summary>
internal interface IStorageJsonValueConverter
{
    /// <summary>
    /// The same converter with <paramref name="naming"/>, or <see langword="null"/> when its options are the
    /// application's own.
    /// </summary>
    ValueConverter? WithEnumNaming(EnumNaming naming);
}

/// <summary>
/// Value converter that serializes/deserializes a property to/from JSON using source-generated metadata.
/// AOT/trimming compatible.
/// </summary>
[PublicAPI]
public sealed class JsonValueConverter<TPropertyType, TContext>(JsonTypeInfo<TPropertyType> typeInfo)
    : ValueConverter<TPropertyType, string>(
        d => JsonSerializer.Serialize(d, typeInfo),
        s => JsonSerializer.Deserialize(s, typeInfo)!
    )
    where TContext : JsonSerializerContext;
