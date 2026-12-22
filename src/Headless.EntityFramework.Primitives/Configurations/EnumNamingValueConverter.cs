// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Serializer;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.EntityFramework;

/// <summary>Stores an enum under the name a host's <see cref="EnumNaming"/> gives it.</summary>
internal sealed class EnumNamingValueConverter<TEnum>(EnumNaming naming)
    : ValueConverter<TEnum, string>(value => naming.GetName(value), text => _Read(naming, text))
    where TEnum : struct, Enum
{
    private static TEnum _Read(EnumNaming naming, string text)
    {
        // Exact, unlike JSON: a row in another spelling would load here and still be missed by every filter on the column.
        return
            naming.TryParse<TEnum>(text, out var value) && text.AsSpan().TrimEnd().SequenceEqual(naming.GetName(value))
            ? value
            : throw new InvalidOperationException(
                $"The stored value '{text}' is not a name of {typeof(TEnum).Name} under the host's enum naming. Update the "
                    + "rows written before the naming was set, or keep member names in the database with "
                    + "EnumStorageNaming.MemberName."
            );
    }
}
