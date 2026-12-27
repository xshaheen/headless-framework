// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Logging.Internal;

namespace Headless.Logging;

/// <summary>
/// Applies every registered <see cref="ILogTextRedactor"/> to text and exceptions that reach telemetry outside the
/// logger factory, so a span or an error-tracker hook masks the same shapes the logs do.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddHeadlessRedaction</c> registers it as a singleton. The framework uses it for exceptions recorded on spans, for
/// span status descriptions, and for strings and <c>char[]</c> buffers (alone or inside a collection or dictionary) on
/// span tags. Resolve it to mask a channel the framework does not write itself, such as an error tracker's before-send
/// hook.
/// </para>
/// <para>
/// Every redactor applies, whatever <see cref="LogTextRedactionScope"/> it was registered with: a scope limits which
/// log entries a pattern scans, and these channels have no log category or level, so a scoped pattern is not allowed
/// to let a value through them.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class LogTextMasker : ILogTextMasker
{
    private readonly ILogTextRedactor[] _redactors;
    private readonly bool _allSpanMatchable;

    internal LogTextMasker(ILogTextRedactor[] redactors)
    {
        _redactors = Argument.IsNotNull(redactors);
        _allSpanMatchable = _redactors.All(static r => r is ISpanLogTextRedactor);
    }

    /// <summary>Whether any text redactor is registered; when not, every call returns its argument.</summary>
    public bool IsEnabled => _redactors.Length > 0;

    /// <summary>
    /// Returns <paramref name="text"/> with every sensitive shape masked, or the same instance when none matched. A
    /// redactor that throws ends the scan and returns <c>System.String (redaction failed: &lt;exception type&gt;)</c>.
    /// </summary>
    /// <param name="text">The text to mask.</param>
    /// <returns>The masked text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public string Mask(string text)
    {
        Argument.IsNotNull(text);

        return _redactors.Length == 0
            ? text
            : RedactionFailure.MaskText(text, static (value, masker) => masker._MaskCore(value), this);
    }

    /// <summary>
    /// Returns <paramref name="value"/> itself when nothing in it matched; otherwise its masked text or masked copy,
    /// the way log property values are masked.
    /// </summary>
    /// <remarks>
    /// A non-string scalar is scanned in its invariant text form, so a 14-digit id held as a <see cref="long"/> is
    /// found. A <c>char[]</c> is scanned as text (<c>byte[]</c> is not). A materialized collection with a custom
    /// <see cref="object.ToString"/> (such as <c>JsonObject</c> or <c>StringValues</c>) is scanned as that text first
    /// before falling back to its elements. A materialized collection is scanned element by element (returning
    /// <c>string?[]</c> when every element is a string or <see langword="null"/>, else <c>object?[]</c>), and a
    /// dictionary or key-value pair collection scans its keys and values separately (returning <c>string[]</c> of
    /// <c>[key, value]</c> pairs on a match), up to 8 levels deep. A non-materialized sequence is never enumerated.
    /// Booleans, GUIDs, enums, and date and time values are returned without being formatted.
    /// </remarks>
    /// <param name="value">The value to mask.</param>
    /// <returns>The value, its masked text, or a masked copy.</returns>
    public object? MaskValue(object? value)
    {
        return _redactors.Length == 0
            ? value
            : ValueMasker.Mask(
                value,
                static (text, masker) => masker._MaskCore(text),
                this,
                _allSpanMatchable ? static (text, masker) => masker._MightMatch(text) : null
            );
    }

    internal object? MaskTagValue(object? value)
    {
        return _redactors.Length == 0
            ? value
            : ValueMasker.MaskTag(
                value,
                static (text, masker) => masker._MaskCore(text),
                this,
                _allSpanMatchable ? static (text, masker) => masker._MightMatch(text) : null
            );
    }

    private string _MaskCore(string text)
    {
        foreach (var redactor in _redactors)
        {
            text = redactor.Redact(text);
        }

        return text;
    }

    private bool _MightMatch(ReadOnlySpan<char> text)
    {
        foreach (var redactor in _redactors)
        {
            if (((ISpanLogTextRedactor)redactor).IsMatch(text))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <paramref name="exception"/> itself when no message or <see cref="Exception.Data"/> value in its chain
    /// matched; otherwise a copy of the same type whose own message, data values, stack trace text, and inner exceptions
    /// are masked, keeping its stack frames, or a <see cref="RedactedException"/> when such a copy cannot be masked. The exception
    /// passed in, and its <see cref="Exception.Data"/>, are never changed.
    /// </summary>
    /// <remarks>
    /// A data value is scanned the way <see cref="MaskValue"/> scans a value, so an id held as a <see cref="long"/> is
    /// found. When one matches, the copy gets a new dictionary with the same keys and masked values.
    /// </remarks>
    /// <param name="exception">The exception to mask.</param>
    /// <returns>The exception to hand to telemetry.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public Exception Mask(Exception exception)
    {
        Argument.IsNotNull(exception);

        return _redactors.Length == 0
            ? exception
            : ExceptionMasker.Mask(exception, static (text, masker) => masker._MaskCore(text), this);
    }
}
