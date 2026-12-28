// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Records the exception a host logs when its start fails, so a test server can report that failure when
/// <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}" /> reports a disposed service
/// provider in its place.
/// </summary>
/// <remarks>
/// The factory's deferred host reads the application's services after the application's entry point has started the
/// host on its own thread. A host whose start fails fast lets the entry point dispose those services first, and the
/// deferred host then throws <see cref="ObjectDisposedException" /> instead of the start failure. The host logs that
/// failure before the entry point disposes anything, and the log is the only public signal that carries it.
/// </remarks>
internal sealed class HostStartupFaultRecorder
{
    /// <summary>The category of the logger the generic host writes its start failure to.</summary>
    internal const string HostCategory = "Microsoft.Extensions.Hosting.Internal.Host";

    /// <summary>The event name the generic host logs a failed start under.</summary>
    internal const string StartupFaultedEventName = "HostedServiceStartupFaulted";

    /// <summary>
    /// The event name the generic host logs when a <see cref="BackgroundService"/> fails under
    /// <see cref="BackgroundServiceExceptionBehavior.StopHost"/> and stops the host.
    /// </summary>
    internal const string BackgroundServiceStoppingHostEventName = "BackgroundServiceStoppingHost";

    private Exception? _fault;

    /// <summary>The first start failure the host logged, or <see langword="null" /> when none was logged.</summary>
    public Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>Registers a logger provider that hands this recorder the start failure of the host <paramref name="services" /> build.</summary>
    /// <param name="services">The host's services.</param>
    public void AddTo(IServiceCollection services)
    {
        // A factory registration, so the host's container owns the provider and disposes it with the host.
        services.AddSingleton<ILoggerProvider>(_ => new FaultLoggerProvider(this));

        // A rule for this provider and category outranks the application's log levels, so a host that silences its
        // own logging still hands the recorder its start failure.
        services.AddLogging(logging => logging.AddFilter<FaultLoggerProvider>(HostCategory, LogLevel.Error));
    }

    /// <summary>
    /// Runs <paramref name="createHost" />, and throws the recorded start failure in place of an
    /// <see cref="ObjectDisposedException" /> it throws (directly or wrapped).
    /// </summary>
    /// <param name="createHost">Builds and starts the host.</param>
    /// <returns>The started host.</returns>
    /// <exception cref="ObjectDisposedException">
    /// <paramref name="createHost" /> threw it and no start failure was logged.
    /// </exception>
    public IHost CreateHost(Func<IHost> createHost)
    {
        try
        {
            return createHost();
        }
        catch (Exception ex) when (TryGetFaultFor(ex) is { } fault)
        {
            ExceptionDispatchInfo.Throw(fault);
            throw;
        }
    }

    /// <summary>
    /// Returns the recorded host fault when <paramref name="exception"/> is or wraps an
    /// <see cref="ObjectDisposedException"/>; otherwise <see langword="null"/>.
    /// </summary>
    public Exception? TryGetFaultFor(Exception exception)
    {
        return Fault is { } fault && _ContainsObjectDisposedException(exception) ? fault : null;
    }

    private static bool _ContainsObjectDisposedException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ObjectDisposedException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (_ContainsObjectDisposedException(inner))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    // Keep the first failure: it is the one the entry point rethrows.
    private void _Record(Exception fault) => Interlocked.CompareExchange(ref _fault, fault, comparand: null);

    private sealed class FaultLoggerProvider(HostStartupFaultRecorder recorder) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) =>
            string.Equals(categoryName, HostCategory, StringComparison.Ordinal) ? this : NullLogger.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (
                exception is not null
                && (
                    string.Equals(eventId.Name, StartupFaultedEventName, StringComparison.Ordinal)
                    || string.Equals(eventId.Name, BackgroundServiceStoppingHostEventName, StringComparison.Ordinal)
                )
            )
            {
                recorder._Record(exception);
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Dispose() { }
    }
}
