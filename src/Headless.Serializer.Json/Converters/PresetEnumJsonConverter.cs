// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Serializer.Converters;

/// <summary>
/// The enum converter a Headless preset adds when the caller chose no naming. Its own type is what lets an
/// <see cref="EnumNaming"/> replace the preset's default and leave the application's choice alone.
/// </summary>
[RequiresDynamicCode("JsonStringEnumConverter creates a converter per enum type at run time.")]
internal sealed class PresetEnumJsonConverter(JsonNamingPolicy? namingPolicy)
    : JsonStringEnumConverter(namingPolicy, allowIntegerValues: false);
