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

    public static bool IsValid(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
        {
            return false;
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }
}
