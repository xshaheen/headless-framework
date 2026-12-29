// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reflection;

namespace Headless.Logging.Internal;

/// <summary>
/// Masks the messages and <see cref="Exception.Data"/> values of an exception and its inner exceptions for every channel
/// that records exceptions.
/// </summary>
/// <remarks>
/// The messages and data values are scanned, not <see cref="Exception.ToString"/>: rendering it would format every stack
/// trace on each recorded exception, which the provider then repeats. A match yields a copy of the original type, so
/// error trackers keep its type and stack frames, with its stack trace text masked too; <see cref="RedactedException"/>
/// is the fallback when the runtime cannot be copied or the copy's message or stack trace would still match.
/// </remarks>
internal static class ExceptionMasker
{
    private static readonly ConcurrentDictionary<Type, bool> _OverridesDataByType = new();

    /// <summary>
    /// Returns <paramref name="exception"/> itself when no message or data value in the chain
    /// matched; otherwise a masked copy, or a <see cref="RedactedException"/>.
    /// </summary>
    public static Exception Mask<TState>(Exception exception, Func<string, TState, string> mask, TState state) =>
        Mask(
            exception,
            static (text, scope) => scope.Mask(text, scope.State),
            static (_, value, scope) => ValueMasker.Mask(value, scope.Mask, scope.State),
            (Mask: mask, State: state)
        );

    /// <summary>
    /// Walks <paramref name="exception"/> and its inner exceptions, applying <paramref name="maskText"/> (when
    /// supplied) to messages and stack traces and <paramref name="maskDataValue"/> to each <see cref="Exception.Data"/>
    /// entry. Returns <paramref name="exception"/> itself when nothing changed.
    /// </summary>
    public static Exception Mask<TState>(
        Exception exception,
        Func<string, TState, string>? maskText,
        Func<object, object?, TState, object?> maskDataValue,
        TState state
    )
    {
        try
        {
            return _MaskCore(exception, maskText, maskDataValue, state);
        }
#pragma warning disable CA1031 // A log call or telemetry mask is the boundary: an unreadable exception node becomes a stand-in rather than failing the caller.
        catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
        {
            return RedactedException.Failed(exception, ex);
        }
    }

    private static Exception _MaskCore<TState>(
        Exception exception,
        Func<string, TState, string>? maskText,
        Func<object, object?, TState, object?> maskDataValue,
        TState state
    )
    {
        Exception[]? inners = null;

        if (exception is AggregateException aggregate)
        {
            var members = aggregate.InnerExceptions;

            for (var i = 0; i < members.Count; i++)
            {
                var masked = Mask(members[i], maskText, maskDataValue, state);

                if (!ReferenceEquals(masked, members[i]))
                {
                    // Copied only once a member changed, so an aggregate with no match costs no array.
                    inners ??= [.. members];
                    inners[i] = masked;
                }
            }
        }
        else if (exception.InnerException is { } innerException)
        {
            var masked = Mask(innerException, maskText, maskDataValue, state);

            if (!ReferenceEquals(masked, innerException))
            {
                inners = [masked];
            }
        }

        var maskedData = _MaskData(exception, maskDataValue, state);
        string? maskedMessage = null;
        var messageChanged = false;

        // AggregateException.Message reads every member's Message: when a member already changed (for example, a
        // throwing member replaced by a stand-in), read the message from the copied aggregate below instead.
        if (maskText is not null && !(exception is AggregateException && inners is not null))
        {
            var message = exception.Message;
            maskedMessage = RedactionFailure.MaskText(message, maskText, state);
            messageChanged = !string.Equals(maskedMessage, message, StringComparison.Ordinal);
        }

        var changed = maskedData is not null || messageChanged;

        if (!changed && inners is null)
        {
            return exception;
        }

        inners ??= exception switch
        {
            AggregateException unchanged => [.. unchanged.InnerExceptions],
            { InnerException: { } unchanged } => [unchanged],
            _ => [],
        };

        if (
            // A copy of a type that overrides Data would still return the original's entries, so it takes the fallback.
            (maskedData is null || !_OverridesDataByType.GetOrAdd(exception.GetType(), _OverridesData))
            && ExceptionCopier.TryGetOwnMessage(exception, out var ownMessage)
            && ExceptionCopier.TryCopy(
                exception,
                ownMessage is null || maskText is null
                    ? ownMessage
                    : RedactionFailure.MaskText(ownMessage, maskText, state),
                inners,
                maskedData,
                out var copy
            )
        )
        {
            if (maskText is null)
            {
                return copy;
            }

            // A subclass can build Message from fields of its own, which the copy does not rewrite, so the copy is
            // used only when its message no longer matches.
            var copiedMessage = copy.Message;

            if (
                string.Equals(
                    RedactionFailure.MaskText(copiedMessage, maskText, state),
                    copiedMessage,
                    StringComparison.Ordinal
                ) && _TryMaskStackTrace(exception, copy, maskText, state)
            )
            {
                return copy;
            }
        }

        return new RedactedException(
            exception,
            maskedMessage ?? exception.Message,
            inners,
            maskedData,
            maskText is null ? static text => text : text => RedactionFailure.MaskText(text, maskText, state)
        );
    }

    /// <summary>
    /// Masks the stack trace text of <paramref name="copy"/>, a copy of <paramref name="original"/>. Returns
    /// <see langword="false"/> when the copy cannot return the masked text, so the caller takes the fallback.
    /// </summary>
    /// <remarks>
    /// The trace is rendered only here, once a message or data value already matched: rendering every recorded
    /// exception's trace to look for a match would cost each one a full format. A rethrown or deserialized exception
    /// carries a remote trace as text, which can hold values; the copy's frames are kept either way.
    /// </remarks>
    private static bool _TryMaskStackTrace<TState>(
        Exception original,
        Exception copy,
        Func<string, TState, string> mask,
        TState state
    )
    {
        if (original.StackTrace is not { } trace)
        {
            return true;
        }

        var masked = RedactionFailure.MaskText(trace, mask, state);

        if (string.Equals(masked, trace, StringComparison.Ordinal))
        {
            return true;
        }

        // A type that overrides StackTrace would still return its own text, which the fallback masks.
        return ExceptionCopier.TrySetStackTrace(copy, masked)
            && string.Equals(copy.StackTrace, masked, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns a new dictionary holding every entry of the exception's <see cref="Exception.Data"/> with its value
    /// transformed by <paramref name="maskDataValue"/>, or <see langword="null"/> when no value changed. Keys are kept
    /// as they are.
    /// </summary>
    private static ListDictionary? _MaskData<TState>(
        Exception exception,
        Func<object, object?, TState, object?> maskDataValue,
        TState state
    )
    {
        // Reading Exception.Data creates the container the first time, and most exceptions never get one, so the field
        // is checked first. A type that overrides Data may keep its entries elsewhere, so it is always read.
        if (
            !_OverridesDataByType.GetOrAdd(exception.GetType(), _OverridesData)
            && ExceptionCopier.TryGetOwnData(exception, out var own)
            && own is null
        )
        {
            return null;
        }

        var data = exception.Data;

        if (data.Count == 0)
        {
            return null;
        }

        List<DictionaryEntry> entries = [with(data.Count)];

        foreach (DictionaryEntry entry in data)
        {
            entries.Add(entry);
        }

        ListDictionary? masked = null;

        for (var i = 0; i < entries.Count; i++)
        {
            var value = maskDataValue(entries[i].Key, entries[i].Value, state);

            if (masked is null)
            {
                if (ReferenceEquals(value, entries[i].Value))
                {
                    continue;
                }

                // Built only once a value changed, keeping the original's order for the entries before it.
                masked = [];

                for (var j = 0; j < i; j++)
                {
                    masked.Add(entries[j].Key, entries[j].Value);
                }
            }

            masked.Add(entries[i].Key, value);
        }

        return masked;
    }

    private static bool _OverridesData(Type type) =>
        type.GetProperty(
            nameof(Exception.Data),
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            typeof(IDictionary),
            Type.EmptyTypes,
            modifiers: null
        )?.GetMethod?.DeclaringType != typeof(Exception);
}
