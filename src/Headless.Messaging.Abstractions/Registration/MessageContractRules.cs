// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>
/// The rules a message contract's name and version must meet. Declaration validates eagerly with them, and the messaging
/// runtime applies the same rules wherever a name or version reaches it.
/// </summary>
internal static class MessageContractRules
{
    /// <summary>The maximum length of a logical message name, matching the relational storage and inbox columns.</summary>
    internal const int MessageNameMaxLength = 200;

    /// <summary>Validates a logical message name: non-blank, at most 200 characters, ASCII letters, digits, dots, hyphens, and underscores.</summary>
    public static void ValidateMessageName(string messageName, string? paramName = null)
    {
        paramName ??= nameof(messageName);
        Argument.IsNotNullOrWhiteSpace(messageName, paramName: paramName);

        if (FindMessageNameError(messageName) is { } error)
        {
            throw new ArgumentException(error, paramName);
        }
    }

    /// <summary>
    /// Returns the format rule that <paramref name="messageName"/> breaks, or <see langword="null"/> when it breaks none.
    /// </summary>
    public static string? FindMessageNameError(string messageName)
    {
        if (messageName.Length > MessageNameMaxLength)
        {
            return $"Message name '{messageName}' exceeds maximum length of {MessageNameMaxLength} characters.";
        }

        if (
            messageName.StartsWith('.', StringComparison.Ordinal) || messageName.EndsWith('.', StringComparison.Ordinal)
        )
        {
            return $"Message name '{messageName}' cannot start or end with a dot.";
        }

        if (messageName.Contains("..", StringComparison.Ordinal))
        {
            return $"Message name '{messageName}' cannot contain consecutive dots.";
        }

        foreach (var c in messageName)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
            {
                return $"Message name '{messageName}' contains invalid character '{c}'. Only ASCII alphanumeric characters, dots, hyphens, and underscores are allowed.";
            }
        }

        return null;
    }

    /// <summary>Validates a contract schema version: non-blank, bounded, with no whitespace or control characters.</summary>
    public static string ValidateContractVersion(string contractVersion)
    {
        Argument.IsNotNullOrWhiteSpace(contractVersion);
        Argument.IsLessThanOrEqualTo(
            contractVersion.Length,
            MessageOptions.ContractVersionMaxLength,
            $"Message contract version must be {MessageOptions.ContractVersionMaxLength} characters or fewer.",
            nameof(contractVersion)
        );

        if (contractVersion.Any(char.IsControl))
        {
            throw new ArgumentException(
                "Message contract version cannot contain control characters.",
                nameof(contractVersion)
            );
        }

        if (contractVersion.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Message contract version cannot contain whitespace.", nameof(contractVersion));
        }

        for (var i = 0; i < contractVersion.Length; i++)
        {
            var c = contractVersion[i];

            if (
                char.IsHighSurrogate(c)
                && i + 1 < contractVersion.Length
                && char.IsLowSurrogate(contractVersion[i + 1])
            )
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                throw new ArgumentException(
                    "Message contract version cannot contain unpaired UTF-16 surrogates.",
                    nameof(contractVersion)
                );
            }
        }

        return contractVersion;
    }
}
