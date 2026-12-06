// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Testing;

/// <summary>
/// One EF Core database command captured by <see cref="DbCommandRecorderInterceptor"/>, including its execution kind,
/// SQL text, and parameter values at execution time.
/// </summary>
/// <param name="Kind">Which command execution entry point ran (<c>Reader</c>, <c>NonQuery</c>, or <c>Scalar</c>).</param>
/// <param name="CommandText">The SQL text executed by the command.</param>
/// <param name="Parameters">Snapshot of parameter names and values in parameter order.</param>
[PublicAPI]
public sealed record RecordedDbCommand(
    DbCommandKinds Kind,
    string CommandText,
    IReadOnlyList<KeyValuePair<string, object?>> Parameters
)
{
    /// <summary>
    /// Gets the value of the first parameter named <paramref name="name"/> (ordinal match, with or without a leading
    /// <c>@</c>), or <see langword="null"/> when absent.
    /// </summary>
    public object? this[string name]
    {
        get
        {
            var normalized = name.TrimStart('@');

            foreach (var (key, value) in Parameters)
            {
                if (string.Equals(key.TrimStart('@'), normalized, StringComparison.Ordinal))
                {
                    return value;
                }
            }

            return null;
        }
    }
}
