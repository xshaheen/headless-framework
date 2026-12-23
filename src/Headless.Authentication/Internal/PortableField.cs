// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication.Internal;

/// <summary>Checks key text before it reaches a store, so every provider refuses the same values.</summary>
internal static class PortableField
{
    public static void Required(string value, int maxLength, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(value, paramName: paramName);
        Argument.IsPortableKey(value, paramName: paramName);
        Argument.IsLessThanOrEqualTo(value.Length, maxLength, paramName: paramName);
    }

    public static void Optional(string? value, int maxLength, string paramName)
    {
        if (value is not null)
        {
            Required(value, maxLength, paramName);
        }
    }
}
