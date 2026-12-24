// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Headless.Testing;

/// <summary>
/// One log entry captured by <see cref="RecordingLoggerProvider"/>, including its formatted message, structured
/// properties, active scopes, and exception.
/// </summary>
/// <param name="Category">The logger category name.</param>
/// <param name="Level">The log level.</param>
/// <param name="EventId">The event identifier.</param>
/// <param name="Message">The formatted log message.</param>
/// <param name="Properties">Structured state properties excluding <c>{OriginalFormat}</c>, in emission order.</param>
/// <param name="Scopes">
/// Key-value properties from active scopes around the log call. When nested scopes share a key, the innermost scope's
/// value wins.
/// </param>
/// <param name="Exception">The exception attached to the log entry, if any.</param>
/// <param name="OriginalFormat">The original message template (<c>{OriginalFormat}</c>), when present in state.</param>
[PublicAPI]
public sealed record RecordedLogEntry(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> Properties,
    IReadOnlyDictionary<string, object?> Scopes,
    Exception? Exception = null,
    string? OriginalFormat = null
)
{
    /// <summary>
    /// Gets the combined text a sink could emit: the formatted message, every structured property as
    /// <c>Key=Value</c>, and the exception text. Useful for redaction and masking assertions.
    /// </summary>
    public string Rendered
    {
        get
        {
            List<string> parts = [Message];

            foreach (var (key, value) in Properties)
            {
                parts.Add($"{key}={Convert.ToString(value, CultureInfo.InvariantCulture)}");
            }

            if (Exception is not null)
            {
                parts.Add(Exception.ToString());
            }

            return string.Join(' ', parts);
        }
    }

    /// <summary>
    /// Gets the value of the first structured property named <paramref name="name"/> (ordinal match), or
    /// <see langword="null"/> when absent.
    /// </summary>
    public object? this[string name]
    {
        get
        {
            foreach (var (key, value) in Properties)
            {
                if (string.Equals(key, name, StringComparison.Ordinal))
                {
                    return value;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Gets the value of the active scope property named <paramref name="name"/> (ordinal match), or
    /// <see langword="null"/> when absent.
    /// </summary>
    public object? Scope(string name)
    {
        return Scopes.TryGetValue(name, out var value) ? value : null;
    }
}
