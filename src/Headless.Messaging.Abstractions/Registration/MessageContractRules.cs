// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>
/// The rules a message contract's name and version must meet. Declaration validates eagerly with them, and the messaging
/// runtime applies the same rules wherever a name or version reaches it.
/// </summary>
internal static class MessageContractRules
{
    /// <summary>Validates a logical message name: non-blank, at most 255 characters, letters, digits, dots, hyphens, and underscores.</summary>
    public static void ValidateMessageName(string messageName)
    {
        Argument.IsNotNullOrWhiteSpace(messageName);

        if (FindMessageNameError(messageName) is { } error)
        {
            throw new ArgumentException(error, nameof(messageName));
        }
    }

    /// <summary>
    /// Returns the format rule that <paramref name="messageName"/> breaks, or <see langword="null"/> when it breaks none.
    /// </summary>
    public static string? FindMessageNameError(string messageName)
    {
        const int maxMessageNameLength = 255;

        if (messageName.Length > maxMessageNameLength)
        {
            return $"Message name '{messageName}' exceeds maximum length of {maxMessageNameLength} characters.";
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
            if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
            {
                return $"Message name '{messageName}' contains invalid character '{c}'. Only alphanumeric characters, dots, hyphens, and underscores are allowed.";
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

        return contractVersion;
    }
}
