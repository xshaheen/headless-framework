// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Headless.Logging.Internal;

/// <summary>Masks the text of every log entry and scope with the registered <see cref="ILogTextRedactor"/>s.</summary>
/// <remarks>
/// It sits beneath the classification and path stages, so it scans copies they already redacted. When nothing matches,
/// the original state and formatter reach the provider untouched, so an entry with nothing to mask costs one scan and
/// no copy.
/// </remarks>
internal sealed class TextScrubbingLogger(ILogger inner, LogTextRedactorRegistration[] registrations, bool hasLogBuffer)
    : ILogger
{
    [ThreadStatic]
    private static string? _renderedMessage;

    // Every registration scans every level unless one is scoped to a higher level, so the common case needs no filter.
    private readonly LogLevel _lowestLevel = registrations.Min(static r => r.MinimumLevel);
    private readonly bool _allSpanMatchable = registrations.All(static r => r.Redactor is ISpanLogTextRedactor);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        // A scope has no level, so every registration scans it.
        if (state is string text)
        {
            return inner.BeginScope(_Scrub(text, LogLevel.None));
        }

        if (LogStatePairs.TryRead(state, out var values))
        {
            return _BeginPairsScope(state, values);
        }

        // Providers print any other scope (an anonymous object, a custom type, a collection) through ToString or by
        // enumerating it, so scan it and box once to keep the reference-equality check valid for clean value types.
        object boxedState = state;
        var scrubbed = _ScrubValue(boxedState, LogLevel.None);

        return ReferenceEquals(scrubbed, boxedState) || scrubbed is null
            ? inner.BeginScope(state)
            : inner.BeginScope(scrubbed);
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        if (!hasLogBuffer && !inner.IsEnabled(logLevel))
        {
            return;
        }

        if (logLevel < _lowestLevel)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }

        // Providers read an exception's text from the object itself, so one whose messages matched is swapped for a
        // masked stand-in before the formatter or any provider sees it.
        if (exception is not null)
        {
            exception = ExceptionMasker.Mask(
                exception,
                static (text, scope) => scope.Logger._ScrubCore(text, scope.Level),
                (Logger: this, Level: logLevel)
            );
        }

        var renderedOk = RedactionFailure.TryRender(state, exception, formatter, out var rendered);
        var message = renderedOk ? _Scrub(rendered, logLevel) : rendered;
        var messageChanged =
            !renderedOk
            || (!ReferenceEquals(message, rendered) && !string.Equals(message, rendered, StringComparison.Ordinal));

        if (typeof(TState).IsValueType && StateScrubber<TState>.IsPropertyList)
        {
            if (StateScrubber<TState>.TryScrub(this, ref state, logLevel, out var scrubbed))
            {
                inner.Log(logLevel, eventId, new ScrubbedState(scrubbed, message), exception, static (s, _) =>
                    s.ToString()
                );
                return;
            }

            if (!messageChanged)
            {
                _LogPreRendered(logLevel, eventId, state, exception, rendered);
                return;
            }

            // Only the text matched: keep every value, replace the message.
            inner.Log(
                logLevel,
                eventId,
                new ScrubbedState(StateScrubber<TState>.Copy(ref state), message),
                exception,
                static (s, _) => s.ToString()
            );
            return;
        }

        if (LogStatePairs.TryRead(state, out var values))
        {
            if (_TryScrub(values, logLevel, out var scrubbed))
            {
                inner.Log(logLevel, eventId, new ScrubbedState(scrubbed, message), exception, static (s, _) =>
                    s.ToString()
                );
                return;
            }

            if (!messageChanged)
            {
                _LogPreRendered(logLevel, eventId, state, exception, rendered);
                return;
            }

            // Only the text matched: keep every value, replace the message.
            inner.Log(logLevel, eventId, new ScrubbedState([.. values], message), exception, static (s, _) =>
                s.ToString()
            );
            return;
        }

        // Non-pair states are scanned through their text the way BeginScope does, even when the rendered message did
        // not match; boxing once keeps the reference-equality check valid for clean value types.
        object? boxedState = state;
        var scrubbedState = _ScrubValue(boxedState, logLevel);
        var stateChanged = !ReferenceEquals(scrubbedState, boxedState);

        if (!messageChanged && !stateChanged)
        {
            _LogPreRendered(logLevel, eventId, state, exception, rendered);
            return;
        }

        var nextState = stateChanged ? scrubbedState as string ?? message : message;
        inner.Log(logLevel, eventId, nextState, exception, (_, _) => message);
    }

    // Reuse the message already formatted for scrubbing without allocating a closure, saving and restoring the
    // thread-local slot so nested log calls during inner.Log see their own rendered text.
    private void _LogPreRendered<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        string rendered
    )
    {
        var previous = _renderedMessage;
        _renderedMessage = rendered;

        try
        {
            inner.Log(logLevel, eventId, state, exception, PreRenderedFormatter<TState>.Instance);
        }
        finally
        {
            _renderedMessage = previous;
        }
    }

    private IDisposable? _BeginPairsScope<TState>(TState state, IReadOnlyList<KeyValuePair<string, object?>> values)
        where TState : notnull
    {
        if (_TryScrub(values, LogLevel.None, out var scrubbed))
        {
            return inner.BeginScope(new ScrubbedState(scrubbed, _ScrubText(state, LogLevel.None)));
        }

        var renderedOk = RedactionFailure.TryRenderText(state, out var rendered);
        var text = renderedOk ? _Scrub(rendered, LogLevel.None) : rendered;
        var textChanged =
            !renderedOk
            || (!ReferenceEquals(text, rendered) && !string.Equals(text, rendered, StringComparison.Ordinal));

        return textChanged ? inner.BeginScope(new ScrubbedState([.. values], text)) : inner.BeginScope(state);
    }

    // Copies the values only once one of them changes; returns false, and no copy, when none did.
    private bool _TryScrub(
        IReadOnlyList<KeyValuePair<string, object?>> values,
        LogLevel logLevel,
        [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
    ) => _TryScrubList(this, ref values, logLevel, out scrubbed);

    // Constrained to the list, so a struct state's Count and indexer are called in place without boxing.
    private static bool _TryScrubList<TList>(
        TextScrubbingLogger logger,
        ref TList values,
        LogLevel logLevel,
        [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
    )
        where TList : IReadOnlyList<KeyValuePair<string, object?>>
    {
        KeyValuePair<string, object?>[]? copy = null;
        var count = values.Count;

        for (var i = 0; i < count; i++)
        {
            var (key, value) = values[i];
            var masked = logger._ScrubValue(value, logLevel);

            if (ReferenceEquals(masked, value))
            {
                continue;
            }

            if (copy is null)
            {
                copy = new KeyValuePair<string, object?>[count];

                for (var j = 0; j < count; j++)
                {
                    copy[j] = values[j];
                }
            }

            copy[i] = new(key, masked);
        }

        scrubbed = copy;

        return copy is not null;
    }

    private static KeyValuePair<string, object?>[] _CopyList<TList>(ref TList values)
        where TList : IReadOnlyList<KeyValuePair<string, object?>>
    {
        var count = values.Count;
        var copy = new KeyValuePair<string, object?>[count];

        for (var i = 0; i < count; i++)
        {
            copy[i] = values[i];
        }

        return copy;
    }

    // Returns the same instance when nothing matched.
    private object? _ScrubValue(object? value, LogLevel logLevel) =>
        ValueMasker.Mask(
            value,
            static (text, scope) => scope.Logger._ScrubCore(text, scope.Level),
            (Logger: this, Level: logLevel),
            _allSpanMatchable ? static (text, scope) => scope.Logger._MightMatch(text, scope.Level) : null
        );

    private string _ScrubText(object state, LogLevel logLevel) =>
        RedactionFailure.TryRenderText(state, out var text) ? _Scrub(text, logLevel) : text;

    private bool _MightMatch(ReadOnlySpan<char> text, LogLevel logLevel)
    {
        foreach (var registration in registrations)
        {
            if (logLevel != LogLevel.None && logLevel < registration.MinimumLevel)
            {
                continue;
            }

            if (((ISpanLogTextRedactor)registration.Redactor).IsMatch(text))
            {
                return true;
            }
        }

        return false;
    }

    // LogLevel.None marks a scope, which every registration scans.
    private string _Scrub(string text, LogLevel logLevel) =>
        RedactionFailure.MaskText(
            text,
            static (value, scope) => scope.Logger._ScrubCore(value, scope.Level),
            (Logger: this, Level: logLevel)
        );

    private string _ScrubCore(string text, LogLevel logLevel)
    {
        foreach (var registration in registrations)
        {
            if (logLevel != LogLevel.None && logLevel < registration.MinimumLevel)
            {
                continue;
            }

            text = registration.Redactor.Redact(text);
        }

        return text;
    }

    private static class PreRenderedFormatter<TState>
    {
        public static readonly Func<TState, Exception?, string> Instance = static (state, _) =>
            _renderedMessage ?? RedactionFailure.RenderText(state);
    }

    private static class StateScrubber<TState>
    {
        private delegate bool TryScrubDelegate(
            TextScrubbingLogger logger,
            ref TState state,
            LogLevel logLevel,
            [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
        );

        private delegate KeyValuePair<string, object?>[] CopyDelegate(ref TState state);

        public static readonly bool IsPropertyList = typeof(IReadOnlyList<
            KeyValuePair<string, object?>
        >).IsAssignableFrom(typeof(TState));

        private static readonly TryScrubDelegate _Scrub = _CreateScrubber();
        private static readonly CopyDelegate _Copy = _CreateCopier();

        public static bool TryScrub(
            TextScrubbingLogger logger,
            ref TState state,
            LogLevel logLevel,
            [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
        ) => _Scrub(logger, ref state, logLevel, out scrubbed);

        public static KeyValuePair<string, object?>[] Copy(ref TState state) => _Copy(ref state);

        private static TryScrubDelegate _CreateScrubber()
        {
            if (!IsPropertyList)
            {
                return _NoOpScrub;
            }

            try
            {
                return typeof(TextScrubbingLogger)
                    .GetMethod(
                        nameof(_TryScrubList),
                        BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly
                    )!
                    .MakeGenericMethod(typeof(TState))
                    .CreateDelegate<TryScrubDelegate>();
            }
            catch (NotSupportedException)
            {
                return _BoxedScrub;
            }
        }

        private static bool _NoOpScrub(
            TextScrubbingLogger logger,
            ref TState state,
            LogLevel logLevel,
            [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
        )
        {
            scrubbed = null;
            return false;
        }

        private static bool _BoxedScrub(
            TextScrubbingLogger logger,
            ref TState state,
            LogLevel logLevel,
            [NotNullWhen(true)] out KeyValuePair<string, object?>[]? scrubbed
        ) => logger._TryScrub((IReadOnlyList<KeyValuePair<string, object?>>)state!, logLevel, out scrubbed);

        private static CopyDelegate _CreateCopier()
        {
            if (!IsPropertyList)
            {
                return static (ref _) => [];
            }

            try
            {
                return typeof(TextScrubbingLogger)
                    .GetMethod(
                        nameof(_CopyList),
                        BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly
                    )!
                    .MakeGenericMethod(typeof(TState))
                    .CreateDelegate<CopyDelegate>();
            }
            catch (NotSupportedException)
            {
                return static (ref state) => [.. (IReadOnlyList<KeyValuePair<string, object?>>)state!];
            }
        }
    }

    private sealed class ScrubbedState(KeyValuePair<string, object?>[] values, string text)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => values.Length;

        public KeyValuePair<string, object?> this[int index] => values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)values).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => text;
    }
}
