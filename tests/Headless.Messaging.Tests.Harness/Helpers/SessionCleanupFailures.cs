// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Tests.Helpers;

/// <summary>
/// Holds what a conformance session failed to clean up until its test class is disposed. xUnit reports a failure of the
/// class's disposal beside the test body's own, while one thrown from the session's <c>await using</c> replaces it.
/// </summary>
[PublicAPI]
public sealed class SessionCleanupFailures
{
    private static readonly ConcurrentDictionary<string, SessionCleanupFailures> _ByTest = new(StringComparer.Ordinal);

    private readonly ConcurrentQueue<Exception> _failures = new();
    private readonly string? _testId;

    private SessionCleanupFailures(string? testId)
    {
        _testId = testId;
    }

    /// <summary>Takes the cleanup failures of the running test from here on, until <see cref="ThrowIfAny"/>.</summary>
    public static SessionCleanupFailures Register()
    {
        var failures = new SessionCleanupFailures(TestContext.Current.Test?.UniqueID);
        if (failures._testId is { } testId)
        {
            _ByTest[testId] = failures;
        }

        return failures;
    }

    /// <summary>Hands the failures to the running test's class, or returns false when that class takes none.</summary>
    public static bool TryDefer(IReadOnlyCollection<Exception> failures)
    {
        if (TestContext.Current.Test?.UniqueID is not { } testId || !_ByTest.TryGetValue(testId, out var deferred))
        {
            return false;
        }

        foreach (var failure in failures)
        {
            deferred._failures.Enqueue(failure);
        }

        return true;
    }

    /// <summary>Stops taking failures and throws the ones it holds.</summary>
    public void ThrowIfAny()
    {
        if (_testId is not null)
        {
            _ByTest.TryRemove(_testId, out _);
        }

        if (!_failures.IsEmpty)
        {
            Throw([.. _failures]);
        }
    }

    [DoesNotReturn]
    public static void Throw(IReadOnlyCollection<Exception> failures)
    {
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures.Single());
        }

        throw new AggregateException("The conformance session failed to clean up.", failures);
    }
}
