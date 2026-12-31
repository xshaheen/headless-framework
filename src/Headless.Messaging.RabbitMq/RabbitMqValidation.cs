// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Checks;

namespace Headless.Messaging.RabbitMq;

internal static partial class RabbitMqValidation
{
    // RabbitMQ naming rules: alphanumeric, dash, underscore, period
    [GeneratedRegex(@"^[a-zA-Z0-9._-]+\z", RegexOptions.Compiled, matchTimeoutMilliseconds: Timeout.Infinite)]
    private static partial Regex NamePattern { get; }

    // RabbitMQ Max length 255 chars
    private const int _MaxNameLength = 255;

    internal static void ValidateQueueName(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsLessThanOrEqualTo(name.Length, _MaxNameLength, "Queue name must not exceed 255 characters");
        Argument.Matches(
            name,
            NamePattern,
            "Queue name must contain only alphanumeric characters, dashes, underscores, and periods"
        );
    }

    internal static void ValidateExchangeName(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsLessThanOrEqualTo(name.Length, _MaxNameLength, "Exchange name must not exceed 255 characters");
        Argument.Matches(
            name,
            NamePattern,
            "Exchange name must contain only alphanumeric characters, dashes, underscores, and periods"
        );
    }

    internal static void ValidateMessageName(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.IsLessThanOrEqualTo(name.Length, _MaxNameLength, "Message name must not exceed 255 characters");
        // Message names can contain wildcards (* and #) in addition to regular name chars
        // But for safety, we validate the same as queue/exchange names for now
        Argument.Matches(
            name,
            NamePattern,
            "Message name must contain only alphanumeric characters, dashes, underscores, and periods"
        );
    }
}
