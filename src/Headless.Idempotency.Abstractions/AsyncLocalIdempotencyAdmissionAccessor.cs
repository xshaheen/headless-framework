// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// <see cref="IIdempotencyAdmissionAccessor" /> implementation backed by <see cref="AsyncLocal{T}" />, providing
/// async-flow-isolated admission context across HTTP requests, messaging consumers, background jobs, and tests.
/// </summary>
[PublicAPI]
public sealed class AsyncLocalIdempotencyAdmissionAccessor : IIdempotencyAdmissionAccessor
{
    /// <summary>
    /// Gets the shared singleton instance so every component in a process observes the same
    /// <see cref="AsyncLocal{T}" /> slot.
    /// </summary>
    public static AsyncLocalIdempotencyAdmissionAccessor Instance { get; } = new();

    private readonly AsyncLocal<IdempotentAdmission?> _current = new();

    private AsyncLocalIdempotencyAdmissionAccessor() { }

    /// <inheritdoc />
    public IdempotentAdmission? Admission => _current.Value;

    /// <inheritdoc />
    [MustDisposeResource]
    public IDisposable Change(IdempotentAdmission? admission)
    {
        var previous = _current.Value;
        _current.Value = admission;
        return new AdmissionScope(_current, previous);
    }

    private sealed class AdmissionScope(AsyncLocal<IdempotentAdmission?> slot, IdempotentAdmission? previous)
        : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            slot.Value = previous;
        }
    }
}
