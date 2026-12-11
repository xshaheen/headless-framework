// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Idempotency;

/// <summary>
/// <see cref="IIdempotencyAdmissionAccessor" /> implementation backed by <see cref="AmbientValue{T}" />, providing
/// async-flow-isolated admission context across HTTP requests, messaging consumers, background jobs, and tests.
/// </summary>
[PublicAPI]
public sealed class AsyncLocalIdempotencyAdmissionAccessor : IIdempotencyAdmissionAccessor
{
    /// <summary>
    /// Gets the shared singleton instance so every component in a process observes the same ambient slot.
    /// </summary>
    public static AsyncLocalIdempotencyAdmissionAccessor Instance { get; } = new();

    private readonly AmbientValue<IdempotentAdmission> _current = new();

    private AsyncLocalIdempotencyAdmissionAccessor() { }

    /// <inheritdoc />
    public IdempotentAdmission? Admission => _current.Current;

    /// <inheritdoc />
    [MustDisposeResource]
    public IDisposable Change(IdempotentAdmission? admission)
    {
        return _current.Push(admission);
    }
}
