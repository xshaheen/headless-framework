// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Specialized;
using Headless.Checks;
using Headless.Logging.Internal;

namespace Headless.Logging;

/// <summary>
/// The stand-in log providers receive for an exception whose message or <see cref="Exception.Data"/> matched a text
/// redactor or classification, when a masked copy of the exception's own type is not possible, or when reading the
/// exception threw during redaction.
/// </summary>
/// <remarks>
/// <para>
/// The redacting logger first copies the exception, keeping its type and stack frames, and masks or redacts the copy's
/// messages and <see cref="Exception.Data"/>. It falls back to this stand-in when the type builds
/// <see cref="Exception.Message"/>, <see cref="Exception.StackTrace"/>, or <see cref="Exception.Data"/> from its own
/// overrides so the copy would still carry the raw value, when the runtime's exception fields are not where it expects
/// them, or when reading the exception threw a contained failure.
/// </para>
/// <para>
/// <see cref="ToString"/> returns the original's full text, masked: the original type name, message, every inner
/// exception, and the stack traces, in the original's own format. <see cref="Message"/> and <see cref="StackTrace"/>
/// return the original's, masked. <see cref="Exception.InnerException"/> and <see cref="InnerExceptions"/> hold the
/// original's inner exceptions, each replaced by its masked copy when its messages or data matched. When the original
/// exception could not be read, <see cref="Message"/> holds a failure placeholder naming the exception type,
/// <see cref="InnerExceptions"/> is empty, and <see cref="Data"/> is empty.
/// </para>
/// <para>
/// <see cref="ToString"/> and <see cref="StackTrace"/> are rendered and masked the first time a provider reads them,
/// then reused, so a provider that never prints the exception pays nothing for them; a failure while reading them
/// returns a placeholder instead of throwing out of the provider.
/// </para>
/// <para>
/// A provider that reports <see cref="object.GetType"/> sees this type; <see cref="OriginalTypeName"/> names the
/// original. <see cref="Exception.TargetSite"/> is <see langword="null"/>. <see cref="Data"/> holds the original's
/// entries, each value redacted or masked the way log property values are; it is a new dictionary when any value
/// changed, so the original's is never changed.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class RedactedException : Exception
{
    private readonly Exception? _original;
    private readonly Func<string, string>? _redact;
    private readonly string _message;
    private readonly IDictionary? _data;
    private string? _stackTrace;
    private string? _text;

    internal RedactedException(
        Exception original,
        string redactedMessage,
        IReadOnlyList<Exception> innerExceptions,
        IDictionary? maskedData,
        Func<string, string> redact
    )
        : base(message: null, innerException: innerExceptions.Count > 0 ? innerExceptions[0] : null)
    {
        _original = Argument.IsNotNull(original);
        _redact = Argument.IsNotNull(redact);
        _message = Argument.IsNotNull(redactedMessage);
        _data = maskedData;

        OriginalTypeName = _OriginalTypeName(original);
        InnerExceptions = innerExceptions;
        HResult = original.HResult;
        HelpLink = original.HelpLink;
        Source = original.Source;
    }

    private RedactedException(Exception original, string failureMessage)
        : base(message: null, innerException: null)
    {
        _message = failureMessage;
        _data = new ListDictionary();

        OriginalTypeName = _OriginalTypeName(original);
        InnerExceptions = [];
        HResult = original.HResult;
    }

    internal static RedactedException Failed(Exception original, Exception failure) =>
        new(original, RedactionFailure.Text(original, failure));

    /// <summary>The full name of the exception type this stands in for, for example <c>System.InvalidOperationException</c>.</summary>
    public string OriginalTypeName { get; }

    /// <summary>
    /// The original's inner exceptions: every member of an <see cref="AggregateException"/>, otherwise its one
    /// <see cref="Exception.InnerException"/>, or none.
    /// </summary>
    public IReadOnlyList<Exception> InnerExceptions { get; }

    /// <inheritdoc />
    public override string Message => _message;

    // A race renders the same text twice and keeps either copy, which is cheaper than a lock on every read.
    /// <inheritdoc />
    public override string? StackTrace => _stackTrace ??= _RenderStackTrace();

    /// <inheritdoc />
    public override IDictionary Data => _data ?? _original!.Data;

    /// <inheritdoc />
    public override string ToString() => _text ??= _RenderToString();

    private string? _RenderStackTrace()
    {
        if (_original is null)
        {
            return null;
        }

        try
        {
            return _original.StackTrace is { } trace ? _redact!(trace) : null;
        }
#pragma warning disable CA1031 // A provider reading StackTrace must never fail because of a throwing override on the original exception.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return RedactionFailure.Text(_original, ex);
        }
    }

    private string _RenderToString()
    {
        if (_original is null)
        {
            return OriginalTypeName + ": " + _message;
        }

        try
        {
            return _redact!(_original.ToString());
        }
#pragma warning disable CA1031 // A provider printing the exception must never fail because of a throwing override on the original exception.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return RedactionFailure.Text(_original, ex);
        }
    }

    private static string _OriginalTypeName(Exception original) =>
        original is RedactedException inner
            ? inner.OriginalTypeName
            : original.GetType().FullName ?? original.GetType().Name;
}
