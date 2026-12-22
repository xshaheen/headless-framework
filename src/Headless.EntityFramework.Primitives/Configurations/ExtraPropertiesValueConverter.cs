// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Serializer;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>
/// EF Core value converter that serializes <c>ExtraProperties</c> to a JSON string for storage and
/// deserializes it back on read. An empty or <c>{}</c> JSON value round-trips to an empty
/// <c>ExtraProperties</c> instance.
/// </summary>
[PublicAPI]
public sealed class ExtraPropertiesValueConverter : ValueConverter<ExtraProperties, string>, IStorageJsonValueConverter
{
    /// <summary>Creates a converter that serializes with the storage preset.</summary>
    public ExtraPropertiesValueConverter()
        : this(JsonConstants.DefaultStorageJsonOptions) { }

    private ExtraPropertiesValueConverter(JsonSerializerOptions options)
        : base(x => _Serialize(x, options), x => _Deserialize(x, options)) { }

    ValueConverter IStorageJsonValueConverter.WithEnumNaming(EnumNaming naming) =>
        new ExtraPropertiesValueConverter(naming.StorageJsonOptions);

    private static string _Serialize(ExtraProperties? extraProperties, JsonSerializerOptions options)
    {
        return JsonSerializer.Serialize(extraProperties, options);
    }

    private static ExtraProperties _Deserialize(string? json, JsonSerializerOptions options)
    {
        return string.IsNullOrEmpty(json) || string.Equals(json, "{}", StringComparison.Ordinal)
            ? []
            : JsonSerializer.Deserialize<ExtraProperties>(json, options) ?? [];
    }
}

/// <summary>
/// EF Core value comparer for <c>ExtraProperties</c>. Two bags are equal when they hold the same keys with values
/// that store the same JSON, regardless of insertion order or boxing, so EF Core saves only bags that actually
/// changed. The snapshot copies the bag, and copies any value that is not a simple immutable value.
/// </summary>
[PublicAPI]
public sealed class ExtraPropertiesValueComparer : ValueComparer<ExtraProperties>, IStorageJsonValueComparer
{
    /// <summary>Creates a comparer that serializes with the storage preset.</summary>
    public ExtraPropertiesValueComparer()
        : this(JsonConstants.DefaultStorageJsonOptions) { }

    private ExtraPropertiesValueComparer(JsonSerializerOptions options)
        : base(
            equalsExpression: (a, b) => HeadlessJsonValueEquality.AreEqual(a, b, options),
            hashCodeExpression: dictionary => HeadlessJsonValueEquality.GetHashCode(dictionary),
            snapshotExpression: d => _Snapshot(d, options)
        ) { }

    ValueComparer IStorageJsonValueComparer.WithEnumNaming(EnumNaming naming) =>
        new ExtraPropertiesValueComparer(naming.StorageJsonOptions);

    private static ExtraProperties _Snapshot(ExtraProperties extraProperties, JsonSerializerOptions options)
    {
        var snapshot = new ExtraProperties();

        foreach (var (key, value) in extraProperties)
        {
            snapshot[key] = HeadlessJsonValueEquality.Snapshot(value, options);
        }

        return snapshot;
    }
}
