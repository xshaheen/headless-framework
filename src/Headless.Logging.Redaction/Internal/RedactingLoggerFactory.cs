// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.Logging;

namespace Headless.Logging.Internal;

/// <summary>
/// Wraps the registered <see cref="ILoggerFactory"/>, whichever stack owns it, so every logger it creates applies the
/// host's redaction before any provider sees an entry.
/// </summary>
/// <remarks>
/// <para>
/// It does two things. A <c>[LoggerMessage]</c> parameter that carries a data classification is redacted through the
/// <see cref="IRedactorProvider"/> and handed to providers as an ordinary value. Microsoft's <c>EnableRedaction</c> does
/// that only when Microsoft's own factory is in charge; under another library's factory the parameter is dropped and
/// the text keeps a literal <c>{Name}</c> hole. And a path an <see cref="ILogPathRedactor"/> recognizes is replaced in ASP.NET
/// Core's request scope and request lines, which the hosting layer writes before any middleware runs; the request lines'
/// query values are replaced too.
/// </para>
/// <para>
/// A property whose name an app classified (<c>ClassifyProperty</c>) is redacted the same way, by name, in every entry
/// and scope, through the same redactor a classification attribute would use, so both yield the same pseudonym.
/// </para>
/// <para>
/// The factory owns the one it wraps, which the container no longer tracks once it is decorated.
/// </para>
/// </remarks>
internal sealed class RedactingLoggerFactory(
    ILoggerFactory inner,
    IRedactorProvider? redactorProvider,
    ILogPathRedactor[] pathRedactors,
    LogTextRedactorRegistration[] textRedactors,
    FrozenDictionary<string, Redactor> propertyRedactors,
    bool hasLogBuffer
) : ILoggerFactory
{
    /// <summary>The category ASP.NET Core's hosting layer opens the request scope and writes the request lines under.</summary>
    internal const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    // Built once: the projection caches each type's shape for every logger the factory creates.
    private readonly ClassifiedObjectProjection? _projection = redactorProvider is null
        ? null
        : new ClassifiedObjectProjection(redactorProvider);

    // One logger per category, as Microsoft's factory keeps: ASP.NET Core's typed results ask for theirs on every
    // response. A provider added later still reaches these, because the inner factory updates the loggers it handed out.
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, static (name, factory) => factory._CreateLogger(name), this);
    }

    private ILogger _CreateLogger(string categoryName)
    {
        var logger = inner.CreateLogger(categoryName);

        // Text scrubbing sits beneath the other stages, so it scans their already-redacted copies.
        // Patterns scoped to other categories are dropped here, so a category none applies to pays nothing.
        LogTextRedactorRegistration[] applicable = [.. textRedactors.Where(r => r.AppliesTo(categoryName))];

        if (applicable.Length > 0)
        {
            logger = new TextScrubbingLogger(logger, applicable, hasLogBuffer);
        }

        var hosting = string.Equals(categoryName, HostingDiagnosticsCategory, StringComparison.Ordinal);

        // A logger with nothing to redact is returned as is, so the wrapper costs nothing on those categories.
        return redactorProvider is null && !hosting
            ? logger
            : new RedactingLogger(
                logger,
                redactorProvider,
                hosting ? pathRedactors : [],
                hosting,
                propertyRedactors,
                _projection,
                hasLogBuffer
            );
    }

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose() => inner.Dispose();

    private sealed class RedactingLogger(
        ILogger inner,
        IRedactorProvider? redactorProvider,
        ILogPathRedactor[] pathRedactors,
        bool redactsQuery,
        FrozenDictionary<string, Redactor> propertyRedactors,
        ClassifiedObjectProjection? projection,
        bool hasLogBuffer
    ) : ILogger
    {
        // The request scope names the path RequestPath; the request lines name it Path, beside a separate PathBase.
        private const string _ScopePathKey = "RequestPath";
        private const string _LinePathKey = "Path";
        private const string _LineQueryKey = "QueryString";

        // Logging's own key for a message's template; its formatted states carry it after the hole values.
        private const string _OriginalFormatKey = "{OriginalFormat}";

        private static readonly CompositeFormat _PlainHoleFormat = CompositeFormat.Parse("{0}");

        // `{@Name}` and `{$Name}` keep the sigil in the key, so a classified name is looked up without it; the span
        // lookup avoids a substring per value. The table ignores case, which supports it; the empty table may not.
        private readonly FrozenDictionary<string, Redactor>.AlternateLookup<ReadOnlySpan<char>> _sigilFreeLookup =
            propertyRedactors.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup) ? lookup : default;

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            var canRedact =
                propertyRedactors.Count > 0
                || (
                    projection is not null
                    && (LogStateShape<TState>.MayCarryObjects || LogStateShape<TState>.MayHaveOwnClassifiedMembers)
                );

            if (canRedact)
            {
                if (LogStatePairs.TryRead(state, out var values))
                {
                    // Own classified members decide the scope whether a pair matched or not, because the state's own
                    // ToString() could expose them.
                    if (
                        projection is not null
                        && LogStateShape<TState>.MayHaveOwnClassifiedMembers
                        && projection.TryProjectOwnMembers(state, out var ownProjected)
                    )
                    {
                        return inner.BeginScope(ownProjected);
                    }

                    if (_MayNeedNamedPass(values) && _TryRedactNames(values, out var named))
                    {
                        var namedScope = new RedactedState(
                            named,
                            _TryRenderTemplate(named, out var rendered)
                                ? rendered
                                : _Rewrite(state.GetType(), RedactionFailure.RenderText(state), values, named)
                        );

                        return _TryRedactRequest(namedScope, _ScopePathKey, query: false, out var namedPath)
                            ? inner.BeginScope(namedPath)
                            : inner.BeginScope(namedScope);
                    }
                }
                else if (
                    projection is not null
                    && LogStateShape<TState>.MayCarryObjects
                    && projection.TryProject(state, captured: false, out var text)
                )
                {
                    return inner.BeginScope(text);
                }
            }

            return _TryRedactRequest(state, _ScopePathKey, query: false, out var redacted)
                ? inner.BeginScope(redacted)
                : inner.BeginScope(state);
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            // Without a log buffer, a level nobody listens to is dropped before any work. With a log buffer
            // registered, disabled levels can be buffered and flushed later, so they run through full redaction.
            if (!hasLogBuffer && !inner.IsEnabled(logLevel))
            {
                return;
            }

            // Enrichers run inside the inner call and see only a collector; this lets one skip a key the entry has.
            using var entry = LoggedEntry.Enter(state);
            _Log(logLevel, eventId, state, exception, formatter);
        }

        private void _Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception is not null && (propertyRedactors.Count > 0 || projection is not null))
            {
                exception = ExceptionMasker.Mask(
                    exception,
                    maskText: null,
                    static (key, value, logger) => logger._RedactExceptionDataValue(key, value),
                    this
                );
            }

            if (
                redactorProvider is not null
                && state is LoggerMessageState { ClassifiedTagsCount: > 0 } classified
                && classified.RedactedTagArray.Length >= classified.ClassifiedTagsCount
            )
            {
                _LogClassified(logLevel, eventId, classified, exception, formatter, redactorProvider);

                return;
            }

            if (
                propertyRedactors.Count > 0
                || (
                    projection is not null
                    && (LogStateShape<TState>.MayCarryObjects || LogStateShape<TState>.MayHaveOwnClassifiedMembers)
                )
            )
            {
                if (LogStatePairs.TryRead(state, out var values))
                {
                    KeyValuePair<string, object?>[]? named = null;
                    var pairsRedacted = _MayNeedNamedPass(values) && _TryRedactNames(values, out named);

                    // Own classified members decide the state whether a pair matched or not, keeping the message free
                    // of both the state's ToString() text and any redacted pair values.
                    if (
                        projection is not null
                        && state is not null
                        && LogStateShape<TState>.MayHaveOwnClassifiedMembers
                        && projection.TryProjectOwnMembers(state, out var ownProjected)
                    )
                    {
                        string message;

                        if (pairsRedacted && _TryRenderTemplate(named!, out var rendered))
                        {
                            message = rendered;
                        }
                        else
                        {
                            message = _ReplaceStateText(
                                state,
                                ownProjected,
                                RedactionFailure.Render(state, exception, formatter)
                            );

                            if (pairsRedacted)
                            {
                                message = _Rewrite(state.GetType(), message, values, named!);
                            }
                        }

                        // Hand on the projected text as the state so providers never receive the raw classified object.
#pragma warning disable CA1873 // False positive: Log checks inner.IsEnabled unless a log buffer is registered.
                        inner.Log(logLevel, eventId, ownProjected, exception, (_, _) => message);
#pragma warning restore CA1873

                        return;
                    }

                    if (pairsRedacted)
                    {
                        var message = _RenderNamed(state, exception, formatter, values, named!);
                        _LogNamed(logLevel, eventId, named!, message, exception);

                        return;
                    }
                }
                else if (
                    projection is not null
                    && state is not null
                    && LogStateShape<TState>.MayCarryObjects
                    && projection.TryProject(state, captured: false, out var projected)
                )
                {
                    _LogProjectedState(logLevel, eventId, state, projected, exception, formatter);

                    return;
                }
            }

            if (_TryRedactRequest(state, _LinePathKey, redactsQuery, out var redacted))
            {
                // The message is rendered from the original state once, then rewritten, so the line keeps whatever
                // shape the hosting layer gives it; the state's own values carry the redacted path and query for
                // structured sinks.
                var message = redacted.Rewrite(RedactionFailure.Render(state, exception, formatter));

                inner.Log(logLevel, eventId, redacted, exception, (_, _) => message);

                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }

        // Whether any value carries a classified name or is an object, looked at before anything is copied. A
        // generated message's values sit in an array, so they are read without going through the list interface.
        private bool _MayNeedNamedPass(IReadOnlyList<KeyValuePair<string, object?>> values)
        {
            if (values is LoggerMessageState generated)
            {
                var tags = generated.TagArray;

                for (var i = 0; i < generated.TagsCount; i++)
                {
                    if (_MayNeed(tags[i]))
                    {
                        return true;
                    }
                }

                return false;
            }

            for (var i = 0; i < values.Count; i++)
            {
                if (_MayNeed(values[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private bool _MayNeed(KeyValuePair<string, object?> pair) =>
            pair.Value is { } value
            && (
                (propertyRedactors.Count > 0 && _TryGetPropertyRedactor(pair.Key, out _))
                || (projection is not null && ClassifiedObjectProjection.MayNeedProjection(value))
            );

        // The generator's state is a thread-local instance it clears once Log returns, so everything a provider might
        // keep is copied out here, and the raw classified values never leave this method.
        private void _LogClassified<TState>(
            LogLevel logLevel,
            EventId eventId,
            LoggerMessageState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter,
            IRedactorProvider provider
        )
        {
            var values = new KeyValuePair<string, object?>[state.TagsCount + state.ClassifiedTagsCount];
            Array.Copy(state.TagArray, values, state.TagsCount);

            // A plain parameter whose name the app classified is redacted here too, so one entry is never half done.
            // The generated formatter reads each plain value from TagArray, so the redacted value goes back there and
            // the text is rendered from it rather than patched afterwards.
            for (var i = 0; i < state.TagsCount && (propertyRedactors.Count > 0 || projection is not null); i++)
            {
                if (_TryRedactNamed(values[i], out var namedValue))
                {
                    values[i] = namedValue;
                    state.TagArray[i] = new(namedValue.Key, _ForGeneratedFormatter(namedValue.Value));
                }
            }

            for (var i = 0; i < state.ClassifiedTagsCount; i++)
            {
                var tag = state.ClassifiedTagArray[i];
                var redactedValue = tag.Value is null
                    ? null
                    : _RedactClassifiedTag(provider, tag.Classifications, tag.Value);

                // The generated formatter renders a classified parameter from RedactedTagArray, the slot Microsoft's
                // own redacting logger fills; filling it here makes the rendered text carry the redacted value too.
                state.RedactedTagArray[i] = new(tag.Name, _ForGeneratedText(redactedValue));
                values[state.TagsCount + i] = new(tag.Name, redactedValue);
            }

            var message = RedactionFailure.Render((TState)(object)state, exception, formatter);

#pragma warning disable CA1873 // False positive: Log checks inner.IsEnabled unless a log buffer is registered.
            inner.Log(logLevel, eventId, new RedactedState(values, message), exception, static (s, _) => s.ToString());
#pragma warning restore CA1873
        }

        private static object _RedactClassifiedTag(
            IRedactorProvider provider,
            DataClassificationSet classifications,
            object value
        )
        {
            Redactor redactor;

            try
            {
                redactor = provider.GetRedactor(classifications);
            }
#pragma warning disable CA1031 // A custom IRedactorProvider can throw: contain it so the log call never fails or leaks the value.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                return RedactionFailure.Text(value, ex);
            }

            return LogPropertyRedactors.Redact(redactor, value);
        }

        private static object? _ForGeneratedFormatter(object? value) =>
            value is string[] items ? string.Join(", ", items) : value;

        private static string? _ForGeneratedText(object? value) =>
            value switch
            {
                null => null,
                string text => text,
                string[] items => string.Join(", ", items),
                _ => value.ToString(),
            };

        private void _LogNamed(
            LogLevel logLevel,
            EventId eventId,
            KeyValuePair<string, object?>[] values,
            string message,
            Exception? exception
        )
        {
            var named = new RedactedState(values, message);

            // ASP.NET Core's request line can carry a classified name beside a credential path and a query.
            if (_TryRedactRequest(named, _LinePathKey, redactsQuery, out var pathRedacted))
            {
                var rewritten = pathRedacted.Rewrite(message);
                inner.Log(logLevel, eventId, pathRedacted, exception, (_, _) => rewritten);

                return;
            }

#pragma warning disable CA1873 // False positive: Log checks inner.IsEnabled unless a log buffer is registered.
            inner.Log(logLevel, eventId, named, exception, static (s, _) => s.ToString());
#pragma warning restore CA1873
        }

        private void _LogProjectedState<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            string projected,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var message = _ReplaceStateText(state, projected, RedactionFailure.Render(state, exception, formatter));

            // Hand on the projected text as the state so providers never receive the raw classified object.
#pragma warning disable CA1873 // False positive: Log checks inner.IsEnabled unless a log buffer is registered.
            inner.Log(logLevel, eventId, projected, exception, (_, _) => message);
#pragma warning restore CA1873
        }

        private static string _ReplaceStateText<TState>(TState state, string projected, string message)
        {
            if (
                RedactionFailure.TryRenderText(state, out var rawText)
                && rawText.Length > 0
                && !string.Equals(rawText, projected, StringComparison.Ordinal)
            )
            {
                message = message.Replace(rawText, projected, StringComparison.Ordinal);
            }

            return message;
        }

        // Copies the values only once a name matches; returns false, and no copy, when none did.
        private bool _TryRedactNames(
            IReadOnlyList<KeyValuePair<string, object?>> values,
            [NotNullWhen(true)] out KeyValuePair<string, object?>[]? named
        )
        {
            named = null;

            for (var i = 0; i < values.Count; i++)
            {
                if (_TryRedactNamed(values[i], out var namedValue))
                {
                    named ??= [.. values];
                    named[i] = namedValue;
                }
            }

            return named is not null;
        }

        // A replaced value is always a string or a string array, which is what the fallback rewrite looks for.
        private bool _TryRedactNamed(KeyValuePair<string, object?> pair, out KeyValuePair<string, object?> named)
        {
            named = pair;

            if (pair.Value is null)
            {
                return false;
            }

            if (!_TryGetPropertyRedactor(pair.Key, out var redactor))
            {
                // An object whose members are classified is replaced by its redacted form; `{@Name}` keeps the `@`
                // in the key, which lets a record's members show as the capture asked.
                if (
                    projection is not null
                    && projection.TryProject(
                        pair.Value,
                        pair.Key.StartsWith('@', StringComparison.Ordinal),
                        out var projected
                    )
                )
                {
                    named = new(pair.Key, projected);

                    return true;
                }

                return false;
            }

            // The same redaction the enrichers and span tags use, so every channel yields one pseudonym per value. The
            // raw text is what logging rendered, which takes even a buffer element by element.
            named = new(pair.Key, LogPropertyRedactors.Redact(redactor, pair.Value));

            return true;
        }

        private object? _RedactExceptionDataValue(object key, object? value)
        {
            if (value is null)
            {
                return null;
            }

            if (key is string name)
            {
                return _TryRedactNamed(new(name, value), out var named) ? named.Value : value;
            }

            return projection is not null && projection.TryProject(value, captured: false, out var projected)
                ? projected
                : value;
        }

        private bool _TryGetPropertyRedactor(string key, [NotNullWhen(true)] out Redactor? redactor)
        {
            if (key.Length > 1 && key[0] is '@' or '$')
            {
                return _sigilFreeLookup.Dictionary is not null
                    ? _sigilFreeLookup.TryGetValue(key.AsSpan(1), out redactor)
                    : propertyRedactors.TryGetValue(key[1..], out redactor);
            }

            return propertyRedactors.TryGetValue(key, out redactor);
        }

        // Renders the text from the redacted values, so a hole's alignment and format never decide whether the raw
        // value survives in the text, and a short value never matches unrelated text. Rewriting the raw rendering is
        // the fallback for a state that carries no template the holes can be matched to.
        private static string _RenderNamed<TState>(
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter,
            IReadOnlyList<KeyValuePair<string, object?>> values,
            KeyValuePair<string, object?>[] named
        )
        {
            // The generated formatter reads each value back from TagArray, whose slots the state's list exposes one for
            // one, so the redacted copy goes there; the generator clears the state once Log returns.
            if (state is LoggerMessageState generated && generated.ClassifiedTagsCount == 0)
            {
                for (var i = 0; i < generated.TagsCount; i++)
                {
                    generated.TagArray[i] = new(named[i].Key, _ForGeneratedFormatter(named[i].Value));
                }

                return RedactionFailure.Render(state, exception, formatter);
            }

            return _TryRenderTemplate(named, out var rendered)
                ? rendered
                : _Rewrite(
                    state?.GetType() ?? typeof(TState),
                    RedactionFailure.Render(state, exception, formatter),
                    values,
                    named
                );
        }

        // Logging's formatted states list the hole values in template order, then the template under
        // "{OriginalFormat}". The template is rendered the way logging renders it: each hole becomes a composite-format
        // item that keeps its alignment and format, formatted with the invariant culture. Returns false, and the
        // caller falls back, when the holes do not line up with the values by position and name.
        private static bool _TryRenderTemplate(
            KeyValuePair<string, object?>[] values,
            [NotNullWhen(true)] out string? rendered
        )
        {
            rendered = null;
            var holeCount = values.Length - 1;

            if (
                holeCount < 0
                || values[holeCount].Value is not string template
                || !string.Equals(values[holeCount].Key, _OriginalFormatKey, StringComparison.Ordinal)
                || LogTemplate.Get(template) is not { } parsed
                || parsed.Holes.Length != holeCount
            )
            {
                return false;
            }

            // The parse is shared, but the names are checked on every call: a state whose values do not match its own
            // template falls back rather than put a value in another hole.
            for (var h = 0; h < holeCount; h++)
            {
                if (!string.Equals(parsed.Holes[h], values[h].Key, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            var inline = default(HoleValues);
            Span<object?> args = holeCount <= HoleValues.Length ? inline[..holeCount] : new object?[holeCount];

            for (var h = 0; h < holeCount; h++)
            {
                // Logging renders a null as "(null)" and a collection element by element; anything else goes to the
                // format item, so a format such as `{Birthday:yyyy-MM-dd}` still applies to a value left as is.
                args[h] = values[h].Value switch
                {
                    null => LogPropertyRedactors.NullText,
                    IEnumerable items and not string => _RenderEnumerableContained(items),
                    var value => value,
                };
            }

            try
            {
                rendered = string.Format(CultureInfo.InvariantCulture, parsed.Format, (ReadOnlySpan<object?>)args);

                return true;
            }
            catch (FormatException)
            {
                // A format the value's own formatter rejects: the raw rendering, rewritten, is the best left.
                return false;
            }
#pragma warning disable CA1031 // A log call is the boundary: a throwing hole becomes its placeholder so the rest of the message stays readable.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                if (!_ReplaceThrowingArgs(parsed, args))
                {
                    return false;
                }

                try
                {
                    rendered = string.Format(CultureInfo.InvariantCulture, parsed.Format, (ReadOnlySpan<object?>)args);

                    return true;
                }
                catch (FormatException)
                {
                    return false;
                }
#pragma warning disable CA1031 // Fall back cleanly if re-rendering still fails with a contained exception.
                catch (Exception retryEx) when (RedactionFailure.IsContained(retryEx))
#pragma warning restore CA1031
                {
                    return false;
                }
            }
        }

        private static bool _ReplaceThrowingArgs(LogTemplate parsed, Span<object?> args)
        {
            var replaced = false;

            for (var h = 0; h < args.Length; h++)
            {
                if (args[h] is not { } value || value is string)
                {
                    continue;
                }

                try
                {
                    var spec = parsed.HoleSpecs[h];
                    _ = spec is null
                        ? string.Format(CultureInfo.InvariantCulture, _PlainHoleFormat, value)
                        : string.Format(CultureInfo.InvariantCulture, "{0" + spec + "}", value);
                }
                catch (FormatException)
                {
                    // Keep the FormatException fallback path for invalid format specifiers.
                }
#pragma warning disable CA1031 // Replace only the throwing hole with its placeholder.
                catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
                {
                    args[h] = RedactionFailure.Text(value, ex);
                    replaced = true;
                }
            }

            return replaced;
        }

        private static string _RenderEnumerableContained(IEnumerable items)
        {
            try
            {
                return _RenderLikeLogging(items);
            }
#pragma warning disable CA1031 // A throwing enumerator or element costs only its own hole.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                return RedactionFailure.Text(items, ex);
            }
        }

        // Logging renders a collection element by element and anything else through ToString, with the invariant culture.
        private static string _RenderLikeLogging(object value)
        {
            if (value is IEnumerable items and not string)
            {
                List<string> rendered = [];

                foreach (var item in items)
                {
                    rendered.Add(
                        item is null
                            ? LogPropertyRedactors.NullText
                            : Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty
                    );
                }

                return string.Join(", ", rendered);
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        // The message is rendered once from the raw values, then each raw value whose redacted copy differs is
        // replaced, the way a credential path is: logging renders a hole with the invariant culture, which is the text
        // replaced here. Only a redacted value is a string or a string array that differs from the raw text.
        private static string _Rewrite(
            Type stateType,
            string message,
            IReadOnlyList<KeyValuePair<string, object?>> values,
            KeyValuePair<string, object?>[] named
        )
        {
            for (var i = 0; i < named.Length; i++)
            {
                if (ReferenceEquals(named[i].Value, values[i].Value))
                {
                    continue;
                }

                var replacement = named[i].Value switch
                {
                    string redacted => redacted,
                    string[] items => string.Join(", ", items),
                    _ => null,
                };

                if (replacement is null || values[i].Value is not { } raw)
                {
                    continue;
                }

                if (!_TryRenderRawText(raw, out var text, out var unreadSequence))
                {
                    if (unreadSequence && !string.Equals(message, stateType.ToString(), StringComparison.Ordinal))
                    {
                        return RedactionFailure.UnreadSequence(stateType);
                    }

                    continue;
                }

                // An empty raw text has nothing to find in the message, and string.Replace rejects it.
                if (text.Length > 0 && !string.Equals(text, replacement, StringComparison.Ordinal))
                {
                    message = message.Replace(text, replacement, StringComparison.Ordinal);
                }
            }

            return message;
        }

        private static bool _TryRenderRawText(object raw, [NotNullWhen(true)] out string? text, out bool unreadSequence)
        {
            unreadSequence = false;

            if (raw is string rawString)
            {
                text = rawString;

                return true;
            }

            if (raw is IEnumerable && !ClassifiedObjectProjection.IsMaterialized(raw.GetType()))
            {
                text = null;
                unreadSequence = true;

                return false;
            }

            try
            {
                text = _RenderLikeLogging(raw);

                return true;
            }
#pragma warning disable CA1031 // A raw value whose text throws could not have been printed by the formatter either.
            catch (Exception ex) when (RedactionFailure.IsContained(ex))
#pragma warning restore CA1031
            {
                text = null;

                return false;
            }
        }

        // The request lines carry the path a path redactor recognizes and the raw query, whose values are as likely to
        // hold a token or an e-mail as the path; the request scope carries the path only.
        private bool _TryRedactRequest<TState>(
            TState state,
            string pathKey,
            bool query,
            out RequestRedactedState redacted
        )
        {
            redacted = null!;

            if (
                (pathRedactors.Length == 0 && !query)
                || state is not IReadOnlyList<KeyValuePair<string, object?>> values
            )
            {
                return false;
            }

            List<(int Index, string Raw, string Redacted)>? changes = null;

            for (var i = 0; i < values.Count; i++)
            {
                var (key, value) = values[i];

                if (value is not string { Length: > 1 } raw)
                {
                    continue;
                }

                if (raw[0] == '/' && string.Equals(key, pathKey, StringComparison.Ordinal))
                {
                    if (ILogPathRedactor.TryRedactAny(pathRedactors, raw, out var path))
                    {
                        (changes ??= []).Add((i, raw, path));
                    }
                }
                else if (
                    query
                    && raw[0] == '?'
                    && string.Equals(key, _LineQueryKey, StringComparison.Ordinal)
                    && QueryValues.Redact(raw) is var redactedQuery
                    && !ReferenceEquals(redactedQuery, raw)
                )
                {
                    // The query goes first: its raw text can hold the path's text (`?next=/files/secret`), so
                    // replacing the path first would change the query text and its own replacement would then miss.
                    (changes ??= []).Insert(0, (i, raw, redactedQuery));
                }
            }

            if (changes is null)
            {
                return false;
            }

            redacted = new RequestRedactedState(values, changes, RedactionFailure.RenderText(state));

            return true;
        }
    }

    // Most templates have a few holes, so their values are passed to the formatter without an array.
    [InlineArray(Length)]
    private struct HoleValues
    {
        public const int Length = 8;

        private object? _first;
    }

    /// <summary>A copy of a classified log state's values, already redacted, with its rendered text.</summary>
    private sealed class RedactedState(KeyValuePair<string, object?>[] values, string text)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => values.Length;

        public KeyValuePair<string, object?> this[int index] => values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)values).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => text;
    }

    /// <summary>
    /// A copy of a log state with its path or query values redacted, rendering as the original text with each raw value
    /// replaced.
    /// </summary>
    private sealed class RequestRedactedState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _values;
        private readonly List<(int Index, string Raw, string Redacted)> _changes;
        private readonly string? _text;

        public RequestRedactedState(
            IReadOnlyList<KeyValuePair<string, object?>> values,
            List<(int Index, string Raw, string Redacted)> changes,
            string? text
        )
        {
            _values = [.. values];

            foreach (var (index, _, redacted) in changes)
            {
                _values[index] = new(_values[index].Key, redacted);
            }

            _changes = changes;
            _text = text is null ? null : Rewrite(text);
        }

        public int Count => _values.Length;

        public KeyValuePair<string, object?> this[int index] => _values[index];

        public string Rewrite(string text)
        {
            foreach (var (_, raw, redacted) in _changes)
            {
                text = text.Replace(raw, redacted, StringComparison.Ordinal);
            }

            return text;
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => _text ?? string.Empty;
    }
}
