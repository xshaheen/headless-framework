// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs.Internal;

/// <summary>
/// Per-attempt state shared between a <see cref="JobContext"/> and any <see cref="JobContext{TArgs}"/> created from
/// it via the base copy constructor. Owns the buffered step output, fatal verdict, serialized write gate, and
/// invalidation latch that stops a stale captured context from mutating state after the attempt ends.
/// </summary>
internal sealed class JobAttemptState : IDisposable
{
    /// <summary>
    /// Fatal non-retryable verdict recorded on an attempt before throwing, so retry predicates are skipped even when
    /// user middleware catches or replaces the exception.
    /// </summary>
    internal sealed record FatalFailure(string Reason, string FailureFingerprint, Exception Exception);

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Func<object?, Type, byte[]>? _serializeValue;
    private readonly Action? _onLeaseLost;
    private readonly Action? _onDeadlineExpired;
    private readonly CancellationToken _attemptToken;
    private readonly HashSet<string>? _declaredDecisionPaths;
    private bool _invalidated;
    private bool _disposed;
    private JobPendingStepResult? _bufferedResult;
    private string? _selectedDecisionPath;
    private FatalFailure? _fatalVerdict;
    private Exception? _unreadableRequest;

    internal JobAttemptState(
        Guid jobId,
        JobType jobType,
        Guid? workflowId,
        long? claimGeneration,
        string? resultName,
        string? resultVersion,
        int maxValueBytes,
        Func<object?, Type, byte[]> serializeValue,
        Action? onLeaseLost = null,
        IReadOnlyCollection<string>? declaredDecisionPaths = null,
        bool isCompensationJob = false,
        Action? onDeadlineExpired = null,
        CancellationToken attemptToken = default
    )
    {
        JobId = jobId;
        JobType = jobType;
        WorkflowId = workflowId;
        ClaimGeneration = claimGeneration;
        ResultName = resultName;
        ResultVersion = resultVersion;
        MaxValueBytes = Argument.IsPositive(maxValueBytes);
        _serializeValue = Argument.IsNotNull(serializeValue);
        _onLeaseLost = onLeaseLost;
        _onDeadlineExpired = onDeadlineExpired;
        _attemptToken = attemptToken;
        _declaredDecisionPaths = declaredDecisionPaths is { Count: > 0 }
            ? new HashSet<string>(declaredDecisionPaths, StringComparer.Ordinal)
            : null;
        IsCompensationJob = isCompensationJob;
    }

    internal Guid JobId { get; }

    internal JobType JobType { get; }

    internal Guid? WorkflowId { get; }

    internal bool IsCompensationJob { get; }

    internal long? ClaimGeneration { get; }

    internal string? ResultName { get; }

    internal string? ResultVersion { get; }

    internal int MaxValueBytes { get; }

    internal bool IsDecider => _declaredDecisionPaths is not null;

    internal bool IsInvalidated
    {
        get
        {
            lock (_stateLock)
            {
                return _invalidated;
            }
        }
    }

    internal FatalFailure? FatalVerdict
    {
        get
        {
            lock (_stateLock)
            {
                return _fatalVerdict;
            }
        }
    }

    internal JobPendingStepResult? BufferedResult
    {
        get
        {
            lock (_stateLock)
            {
                return _bufferedResult;
            }
        }
    }

    internal string? SelectedDecisionPath
    {
        get
        {
            lock (_stateLock)
            {
                return _selectedDecisionPath;
            }
        }
    }

    /// <summary>
    /// Buffers the serialized step output for this attempt, enforcing workflow-step eligibility, bound key match,
    /// single-assignment, and uncompressed byte-size limits. Validation failures record a fatal non-retryable verdict
    /// before throwing so catching middleware cannot convert an invalid output into a success or retry.
    /// </summary>
    internal void SetResult<T>(JobStepKey<T> key, T value)
    {
        Argument.IsNotNull(key);

        lock (_stateLock)
        {
            _EnsureMutableLocked();

            if (WorkflowId is null || JobType != JobType.TimeJob || IsCompensationJob)
            {
                throw _RecordInvalidOutputLocked("Step results can only be set inside a forward workflow step.");
            }

            if (ResultName is null || ResultVersion is null)
            {
                throw _RecordInvalidOutputLocked(
                    $"This workflow step is not bound to an output key and cannot set result '{key.Name}'."
                );
            }

            if (
                !string.Equals(ResultName, key.Name, StringComparison.Ordinal)
                || !string.Equals(ResultVersion, key.Version, StringComparison.Ordinal)
            )
            {
                throw _RecordInvalidOutputLocked(
                    $"This workflow step is bound to output '{ResultName}' (version '{ResultVersion}'), not '{key.Name}' (version '{key.Version}')."
                );
            }

            if (_bufferedResult is not null)
            {
                throw _RecordInvalidOutputLocked($"Step result '{key.Name}' has already been set for this attempt.");
            }
        }

        byte[] payload;
        try
        {
            payload = _serializeValue!(value, typeof(T));
        }
        catch (Exception ex)
            when (ex
                    is InvalidOperationException
                        or InvalidDataException
                        or JsonException
                        or NotSupportedException
                        or ArgumentException
            )
        {
            lock (_stateLock)
            {
                _EnsureActiveLocked();
                throw _RecordInvalidOutputLocked(ex.Message, ex);
            }
        }

        lock (_stateLock)
        {
            _EnsureMutableLocked();

            if (_bufferedResult is not null)
            {
                throw _RecordInvalidOutputLocked($"Step result '{key.Name}' has already been set for this attempt.");
            }

            _bufferedResult = new JobPendingStepResult
            {
                Name = key.Name,
                Version = key.Version,
                Payload = payload,
            };
        }
    }

    /// <summary>
    /// Buffers the selected decision path for this attempt, enforcing forward workflow step eligibility, decider node
    /// membership, declared path validity, and no conflicting choice. Invalid calls record a fatal non-retryable
    /// verdict before throwing so catching middleware cannot turn an invalid decision into a success or retry.
    /// </summary>
    internal void Decide(JobDecisionPath path)
    {
        Argument.IsNotNull(path);

        lock (_stateLock)
        {
            _EnsureMutableLocked();

            if (WorkflowId is null || JobType != JobType.TimeJob || IsCompensationJob)
            {
                throw _RecordInvalidDecisionLocked(
                    "Decisions can only be recorded inside a forward workflow decider step."
                );
            }

            if (_declaredDecisionPaths is null)
            {
                throw _RecordInvalidDecisionLocked(
                    $"This workflow step is not a decider node and cannot select decision path '{path.Name}'."
                );
            }

            if (!_declaredDecisionPaths.Contains(path.Name))
            {
                throw _RecordInvalidDecisionLocked(
                    $"Decision path '{path.Name}' is not declared on this decider step."
                );
            }

            if (_selectedDecisionPath is not null)
            {
                if (!string.Equals(_selectedDecisionPath, path.Name, StringComparison.Ordinal))
                {
                    throw _RecordInvalidDecisionLocked(
                        $"Conflicting decision: path '{_selectedDecisionPath}' was already selected on this attempt; cannot select '{path.Name}'."
                    );
                }

                return;
            }

            _selectedDecisionPath = path.Name;
        }
    }

    /// <summary>
    /// Verifies that a decider step selected a path before succeeding. When missing, records a fatal non-retryable
    /// <see cref="JobFailureFingerprints.InvalidDecision"/> verdict and returns it.
    /// </summary>
    internal FatalFailure? RecordMissingDecisionIfNeeded()
    {
        lock (_stateLock)
        {
            if (_fatalVerdict is { } existing)
            {
                return existing;
            }

            if (_declaredDecisionPaths is null || _selectedDecisionPath is not null)
            {
                return null;
            }

            _ = _RecordInvalidDecisionLocked("Decider step completed without selecting a declared decision path.");
            return _fatalVerdict;
        }
    }

    /// <summary>
    /// Records the failure to decode this run's stored request, so the attempt it ends is not retried.
    /// </summary>
    internal void RecordUnreadableRequest(Exception exception)
    {
        Argument.IsNotNull(exception);

        lock (_stateLock)
        {
            _unreadableRequest ??= exception;
        }
    }

    /// <summary>
    /// Whether <paramref name="failure"/> is the recorded decode failure or carries it as a cause. Matching the instance
    /// keeps a run that handled the unreadable request, or whose handler threw a <c>JsonException</c> of its own, on the
    /// ordinary retry path.
    /// </summary>
    internal bool IsUnreadableRequest(Exception failure)
    {
        Argument.IsNotNull(failure);

        Exception? unreadable;
        lock (_stateLock)
        {
            unreadable = _unreadableRequest;
        }

        return unreadable is not null && _HasCause(failure, unreadable);
    }

    private static bool _HasCause(Exception failure, Exception cause)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (ReferenceEquals(current, cause))
            {
                return true;
            }

            if (current is AggregateException { InnerExceptions.Count: > 1 } aggregate)
            {
                return aggregate.InnerExceptions.Any(inner => _HasCause(inner, cause));
            }
        }

        return false;
    }

    /// <summary>
    /// Records an intentional non-retryable fatal failure verdict on this attempt before throwing.
    /// </summary>
    internal JobFailedException RecordIntentionalFailure(string reason)
    {
        Argument.IsNotNullOrWhiteSpace(reason);

        lock (_stateLock)
        {
            _EnsureActiveLocked();

            var exception = new JobFailedException(reason);
            _fatalVerdict ??= new FatalFailure(reason, JobFailureFingerprints.IntentionalFailure, exception);
            return exception;
        }
    }

    /// <summary>
    /// Records an error the handler returned as this attempt's non-retryable fatal failure verdict, so nothing that
    /// fails while the attempt unwinds, such as a scoped service that throws when it disposes, turns it into a retry.
    /// </summary>
    internal void RecordReturnedError(Exception exception, string failureFingerprint)
    {
        Argument.IsNotNull(exception);

        lock (_stateLock)
        {
            _EnsureActiveLocked();
            _fatalVerdict ??= new FatalFailure(exception.Message, failureFingerprint, exception);
        }
    }

    internal void EnsureForwardWorkflowStep(string errorMessage)
    {
        lock (_stateLock)
        {
            _EnsureMutableLocked();
            if (WorkflowId is null || JobType != JobType.TimeJob || IsCompensationJob)
            {
                throw new InvalidOperationException(errorMessage);
            }
        }
    }

    /// <summary>
    /// Runs an asynchronous attempt-scoped write (such as <c>SaveCheckpointAsync</c> or
    /// <c>RegisterCompensationAsync</c>) strictly serialized under the attempt write gate, refusing stale captured
    /// contexts both before and after acquiring the gate.
    /// </summary>
    internal async Task ExecuteSerializedWriteAsync(
        Func<CancellationToken, Task<bool>> write,
        CancellationToken cancellationToken,
        string fenceLostMessage = "The job attempt lost its lease fence while saving a checkpoint."
    )
    {
        EnsureMutable();

        using var linked = _attemptToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _attemptToken)
            : null;
        var effectiveToken = linked?.Token ?? cancellationToken;

        var entered = false;
        try
        {
            await _writeGate.WaitAsync(effectiveToken).ConfigureAwait(false);
            entered = true;

            EnsureMutable();

            var saved = await write(effectiveToken).ConfigureAwait(false);
            if (!saved)
            {
                if (TryInvalidate())
                {
                    _onLeaseLost?.Invoke();
                }

                throw new OperationCanceledException(fenceLostMessage);
            }
        }
        catch (ObjectDisposedException)
        {
            throw _StaleContextException();
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during shutdown; nothing to release.
                }
            }
        }
    }

    internal async Task ExecuteSerializedCompensationWriteAsync(
        Func<CancellationToken, Task<JobCompensationRegistrationOutcome>> write,
        CancellationToken cancellationToken
    )
    {
        EnsureMutable();

        using var linked = _attemptToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _attemptToken)
            : null;
        var effectiveToken = linked?.Token ?? cancellationToken;

        var entered = false;
        try
        {
            await _writeGate.WaitAsync(effectiveToken).ConfigureAwait(false);
            entered = true;

            EnsureMutable();

            var outcome = await write(effectiveToken).ConfigureAwait(false);
            if (outcome is JobCompensationRegistrationOutcome.Registered or JobCompensationRegistrationOutcome.Replayed)
            {
                return;
            }

            var transitioned = TryInvalidate();

            if (outcome == JobCompensationRegistrationOutcome.DeadlineExpired)
            {
                if (transitioned)
                {
                    _onDeadlineExpired?.Invoke();
                }

                throw new OperationCanceledException("The workflow deadline elapsed while registering a compensation.");
            }

            if (transitioned)
            {
                _onLeaseLost?.Invoke();
            }

            throw new OperationCanceledException(
                "The job attempt lost its lease fence while registering a compensation."
            );
        }
        catch (ObjectDisposedException)
        {
            throw _StaleContextException();
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _writeGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during shutdown; nothing to release.
                }
            }
        }
    }

    internal byte[] SerializeValue<T>(T value)
    {
        EnsureMutable();
        return _serializeValue!(value, typeof(T));
    }

    internal void EnsureActive()
    {
        lock (_stateLock)
        {
            _EnsureActiveLocked();
        }
    }

    internal void EnsureMutable()
    {
        lock (_stateLock)
        {
            _EnsureMutableLocked();
        }
    }

    /// <summary>
    /// Marks this attempt context inactive immediately without waiting for an in-flight write to finish, used when an
    /// execution timeout abandons an uncooperative handler so no subsequent call on the stale context can start.
    /// Returns <see langword="true"/> only for the caller that transitions the context from active to invalidated.
    /// </summary>
    internal bool TryInvalidate()
    {
        lock (_stateLock)
        {
            if (_invalidated)
            {
                return false;
            }

            _invalidated = true;
            return true;
        }
    }

    /// <summary>
    /// Marks this attempt context inactive and waits for any in-flight serialized write to finish so a later
    /// in-process attempt cannot race with a stale captured context.
    /// </summary>
    internal async ValueTask InvalidateAsync()
    {
        lock (_stateLock)
        {
            if (_invalidated)
            {
                return;
            }

            _invalidated = true;
        }

        // Wait for any in-flight serialized write from this attempt to finish before another attempt starts.
        await _writeGate.WaitAsync().ConfigureAwait(false);
        _writeGate.Release();
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            _invalidated = true;
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _writeGate.Dispose();
    }

    private void _EnsureActiveLocked()
    {
        if (_invalidated || _disposed)
        {
            throw _StaleContextException();
        }
    }

    private void _EnsureMutableLocked()
    {
        _EnsureActiveLocked();

        if (_fatalVerdict is { } fatal)
        {
            throw new InvalidOperationException(
                "Cannot modify step results or checkpoints after a fatal failure verdict has been recorded on this attempt.",
                fatal.Exception
            );
        }
    }

    private InvalidOperationException _RecordInvalidOutputLocked(string message, Exception? inner = null)
    {
        var exception = inner is null
            ? new InvalidOperationException(message)
            : new InvalidOperationException(message, inner);

        _fatalVerdict ??= new FatalFailure(message, JobFailureFingerprints.InvalidStepOutput, exception);

        return exception;
    }

    private InvalidOperationException _RecordInvalidDecisionLocked(string message)
    {
        var exception = new InvalidOperationException(message);
        _fatalVerdict ??= new FatalFailure(message, JobFailureFingerprints.InvalidDecision, exception);
        return exception;
    }

    private static InvalidOperationException _StaleContextException() =>
        new("This job attempt context is no longer active; do not reuse a JobContext after its attempt ends.");
}
