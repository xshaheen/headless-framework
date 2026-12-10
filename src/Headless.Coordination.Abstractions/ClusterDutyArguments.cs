// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Coordination;

/// <summary>The declaration rules every <see cref="IClusterDutyElection"/> shares.</summary>
internal static class ClusterDutyArguments
{
    // Names become JSON keys in the liveness row and fields in the Redis member payload, so they stay short and exact.
    public const int MaxNameLength = 200;

    public static void Validate(string name, TimeSpan interval)
    {
        Argument.IsNotNullOrWhiteSpace(name);
        Argument.HasMaxLength(name, MaxNameLength);

        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "A cluster duty name must not start or end with white space, because every host must declare the exact same name.",
                nameof(name)
            );
        }

        // Zero is a valid sweep cadence (a loop that sweeps back to back), so only a negative interval is refused.
        Argument.IsPositiveOrZero(interval);
    }

    public static InvalidOperationException AlreadyDeclared(string name)
    {
        return new InvalidOperationException(
            $"The cluster duty '{name}' is already declared on this host; dispose its handle before declaring it again."
        );
    }
}
