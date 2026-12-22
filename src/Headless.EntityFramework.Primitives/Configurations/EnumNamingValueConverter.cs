// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>Stores an enum under the name a host's <see cref="EnumNaming"/> gives it.</summary>
internal sealed class EnumNamingValueConverter<TEnum> : ValueConverter<TEnum, string>
    where TEnum : struct, Enum
{
    public EnumNamingValueConverter(EnumNaming naming)
        : this(naming.For<TEnum>()) { }

    private EnumNamingValueConverter(EnumNames names)
        : base(value => _Write(names, value), text => _Read(names, text)) { }

    private static string _Write(EnumNames names, TEnum value) =>
        names.GetName(value)
        ?? throw new ArgumentOutOfRangeException(nameof(value), value, $"No name for {typeof(TEnum).Name}.");

    private static TEnum _Read(EnumNames names, string text)
    {
        // Exact, unlike JSON: a row in another spelling would load here and still be missed by every filter on the column.
        return names.TryReadColumn<TEnum>(text, out var value)
            ? value
            : throw new InvalidOperationException(
                $"The stored value '{text}' is not a name of {typeof(TEnum).Name} under the host's enum naming. Update the "
                    + "rows written before the naming was set, or keep member names in the database with "
                    + "EnumStorageNaming.MemberName."
            );
    }
}
