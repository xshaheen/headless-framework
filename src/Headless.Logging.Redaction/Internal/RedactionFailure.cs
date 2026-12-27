// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Logging.Internal;

/// <summary>
/// What a log value becomes when redacting it threw: a log call never fails because of a value, and the raw value never
/// reaches a provider in its place.
/// </summary>
internal static class RedactionFailure
{
    /// <summary>
    /// Whether a failure is contained. Running out of memory is not a property of the value, so it is never swallowed.
    /// </summary>
    public static bool IsContained(Exception exception) => exception is not OutOfMemoryException;

    /// <summary>The value's type and the exception type, never the exception message, which can quote the value.</summary>
    public static string Text(object value, Exception exception) => Text(value.GetType(), exception);

    /// <summary>The type and the exception type, never the exception message, which can quote the value.</summary>
    public static string Text(Type type, Exception exception) =>
        type + " (redaction failed: " + exception.GetType().Name + ")";

    /// <summary>What a message becomes when rewriting it would have had to enumerate a non-materialized sequence.</summary>
    public static string UnreadSequence(Type type) => type + " (redaction failed: unread sequence)";

    /// <summary>Runs a log formatter, returning a placeholder instead of letting a failure escape the log call.</summary>
    public static string Render<TState>(TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        _ = TryRender(state, exception, formatter, out var text);

        return text;
    }

    /// <summary>
    /// Runs a log formatter; returns <see langword="false"/> with a placeholder when formatting threw a contained failure.
    /// </summary>
    public static bool TryRender<TState>(
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter,
        out string text
    )
    {
        try
        {
            text = formatter(state, exception);

            return true;
        }
#pragma warning disable CA1031 // A log call is the boundary: a throwing formatter must never fail the caller.
        catch (Exception ex) when (IsContained(ex))
#pragma warning restore CA1031
        {
            text = Text(state?.GetType() ?? typeof(TState), ex);

            return false;
        }
    }

    /// <summary>Reads <c>ToString()</c> on a state, returning a placeholder when it throws a contained failure.</summary>
    public static string RenderText(object? value)
    {
        _ = TryRenderText(value, out var text);

        return text;
    }

    /// <summary>
    /// Reads <c>ToString()</c> on a state; returns <see langword="false"/> with a placeholder when it threw a contained
    /// failure.
    /// </summary>
    public static bool TryRenderText(object? value, out string text)
    {
        if (value is null)
        {
            text = string.Empty;

            return true;
        }

        try
        {
            text = value.ToString() ?? string.Empty;

            return true;
        }
#pragma warning disable CA1031 // A log call is the boundary: a throwing ToString must never fail the caller.
        catch (Exception ex) when (IsContained(ex))
#pragma warning restore CA1031
        {
            text = Text(value, ex);

            return false;
        }
    }

    /// <summary>Runs a text mask delegate, returning a placeholder instead of letting a throwing redactor escape.</summary>
    public static string MaskText<TState>(string text, Func<string, TState, string> mask, TState state)
    {
        try
        {
            return mask(text, state);
        }
#pragma warning disable CA1031 // A log call or telemetry mask is the boundary: a throwing text redactor fails closed.
        catch (Exception ex) when (IsContained(ex))
#pragma warning restore CA1031
        {
            return Text(typeof(string), ex);
        }
    }
}
