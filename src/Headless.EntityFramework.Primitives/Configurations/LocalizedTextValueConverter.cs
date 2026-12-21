// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>
/// EF Core value converter that serializes <see cref="LocalizedText"/> as a compact flat JSON object
/// (<c>{"ar":"...","en":"..."}</c>) and deserializes it back on read. An empty string or <c>{}</c> round-trips to
/// <see cref="LocalizedText.Empty"/>.
/// </summary>
[PublicAPI]
public sealed class LocalizedTextValueConverter()
    : ValueConverter<LocalizedText, string>(x => x.ToJson(), x => _Deserialize(x))
{
    private static LocalizedText _Deserialize(string? json)
    {
        return string.IsNullOrWhiteSpace(json) || string.Equals(json, "{}", StringComparison.Ordinal)
            ? LocalizedText.Empty
            : LocalizedText.Parse(json);
    }
}

/// <summary>
/// EF Core value comparer for immutable <see cref="LocalizedText"/> values using structural equality and an
/// allocation-free identity snapshot.
/// </summary>
[PublicAPI]
public sealed class LocalizedTextValueComparer()
    : ValueComparer<LocalizedText>(
        equalsExpression: (left, right) => left == right,
        hashCodeExpression: value => value.GetHashCode(),
        snapshotExpression: value => value
    );
