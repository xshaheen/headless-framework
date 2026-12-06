// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Headless.Checks;
using Microsoft.Extensions.Logging;

namespace Headless.Testing;

/// <summary>
/// Thread-safe in-memory <see cref="ILoggerProvider"/> that records <see cref="RecordedLogEntry"/> items together with
/// their structured state and async-local scopes.
/// </summary>
/// <remarks>
/// <para>
/// Safe to share across multiple hosts or <c>ILoggerFactory</c> instances (for example a base test host and derived
/// variants): scope tracking uses a provider-owned <see cref="AsyncLocal{T}"/> stack rather than
/// <see cref="ISupportExternalScope"/>, so adding the provider to a second factory does not overwrite the first
/// factory's scopes, and <see cref="Dispose"/> is a no-op so stopping one host does not break recording on another.
/// </para>
/// <para>
/// Scopes are tracked across every category even when <c>categoryFilter</c> restricts which entries are recorded,
/// because code under test commonly opens scopes on its own logger category while a probe or downstream component logs
/// under another category.
/// </para>
/// </remarks>
/// <param name="categoryFilter">
/// Optional predicate selecting which logger categories are recorded. When <see langword="null"/>, every category is
/// recorded.
/// </param>
/// <param name="minLevel">Minimum <see cref="LogLevel"/> to record. Defaults to <see cref="LogLevel.Trace"/>.</param>
[PublicAPI]
public sealed class RecordingLoggerProvider(
    Func<string, bool>? categoryFilter = null,
    LogLevel minLevel = LogLevel.Trace
) : ILoggerProvider
{
    private const string _OriginalFormatKey = "{OriginalFormat}";

    private readonly Func<string, bool>? _categoryFilter = categoryFilter;
    private readonly LogLevel _minLevel = minLevel;
    private readonly AsyncLocal<ImmutableStack<object>?> _scopes = new();
    private readonly ConcurrentQueue<RecordedLogEntry> _entries = new();

    /// <summary>
    /// Creates a provider that records entries whose category equals <paramref name="categoryPrefix"/> or starts with
    /// <c>{categoryPrefix}.</c>, at or above <paramref name="minLevel"/>.
    /// </summary>
    /// <param name="categoryPrefix">Exact category name or dot-delimited namespace prefix to record.</param>
    /// <param name="minLevel">Minimum <see cref="LogLevel"/> to record. Defaults to <see cref="LogLevel.Trace"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="categoryPrefix"/> is <see langword="null"/> or whitespace.</exception>
    public RecordingLoggerProvider(string categoryPrefix, LogLevel minLevel = LogLevel.Trace)
        : this(_CreatePrefixFilter(categoryPrefix), minLevel) { }

    /// <summary>Gets the recorded log entries, oldest first. Safe to read while other threads log.</summary>
    public IReadOnlyList<RecordedLogEntry> Entries => [.. _entries];

    /// <summary>Removes all recorded entries.</summary>
    public void Clear()
    {
        _entries.Clear();
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        Argument.IsNotNull(categoryName);

        var records = _categoryFilter is null || _categoryFilter(categoryName);

        return new RecordingLogger(this, categoryName, records);
    }

    /// <summary>
    /// Creates a typed <see cref="ILogger{TCategoryName}"/> backed by this provider without building an
    /// <see cref="ILoggerFactory"/>.
    /// </summary>
    /// <typeparam name="T">The category type.</typeparam>
    public ILogger<T> CreateLogger<T>()
    {
        var categoryName = _CategoryName(typeof(T));
        var records = _categoryFilter is null || _categoryFilter(categoryName);

        return new TypedRecordingLogger<T>(new RecordingLogger(this, categoryName, records));
    }

    /// <inheritdoc />
    public void Dispose() { }

    private static string _CategoryName(Type type)
    {
        var name = type.FullName ?? type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);

        if (tick >= 0)
        {
            name = name[..tick];
        }

        return name.Replace('+', '.');
    }

    private static Func<string, bool> _CreatePrefixFilter(string categoryPrefix)
    {
        Argument.IsNotNullOrWhiteSpace(categoryPrefix);

        return category =>
            string.Equals(category, categoryPrefix, StringComparison.Ordinal)
            || (
                category.Length > categoryPrefix.Length
                && category.StartsWith(categoryPrefix, StringComparison.Ordinal)
                && category[categoryPrefix.Length] == '.'
            );
    }

    private sealed class RecordingLogger(RecordingLoggerProvider owner, string category, bool records) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull
        {
            var previous = owner._scopes.Value;
            owner._scopes.Value = (previous ?? []).Push(state);

            return new ScopePop(owner._scopes, previous);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return records && logLevel != LogLevel.None && logLevel >= owner._minLevel;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Argument.IsNotNull(formatter);

            if (!IsEnabled(logLevel))
            {
                return;
            }

            List<KeyValuePair<string, object?>> properties = [];
            string? originalFormat = null;

            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    if (string.Equals(pair.Key, _OriginalFormatKey, StringComparison.Ordinal))
                    {
                        originalFormat = pair.Value?.ToString();
                    }
                    else
                    {
                        properties.Add(pair);
                    }
                }
            }

            // Stack enumerates innermost first, so TryAdd lets an inner scope win over an outer scope with the same key.
            var scopes = new Dictionary<string, object?>(StringComparer.Ordinal);

            foreach (var scope in owner._scopes.Value ?? [])
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> scopePairs)
                {
                    foreach (var (key, value) in scopePairs)
                    {
                        if (!string.Equals(key, _OriginalFormatKey, StringComparison.Ordinal))
                        {
                            scopes.TryAdd(key, value);
                        }
                    }
                }
            }

            owner._entries.Enqueue(
                new RecordedLogEntry(
                    category,
                    logLevel,
                    eventId,
                    formatter(state, exception),
                    properties,
                    scopes,
                    exception,
                    originalFormat
                )
            );
        }
    }

    private sealed class TypedRecordingLogger<T>(RecordingLogger inner) : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class ScopePop(AsyncLocal<ImmutableStack<object>?> scopes, ImmutableStack<object>? previous)
        : IDisposable
    {
        public void Dispose() => scopes.Value = previous;
    }
}
