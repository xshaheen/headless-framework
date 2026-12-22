// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Testing.Internal;

// Compiled into each testing package so a consumer needs only its own sender contracts.
internal sealed class SendRecorder<TKey, TRequest, TResponse, TAttempt>(
    Func<TRequest, IEnumerable<TKey>> recipients,
    Func<TResponse, bool> succeeded,
    Func<TResponse> defaultResponse,
    Func<TRequest, TResponse, TAttempt> createAttempt
)
    where TKey : notnull
    where TResponse : class
    where TAttempt : class
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, Queue<TResponse>> _scripts = [];
    private readonly List<TAttempt> _accepted = [];
    private List<TAttempt> _attempts = [];
    private TaskCompletionSource? _changed;

    public IReadOnlyList<TAttempt> Attempts
    {
        get
        {
            lock (_gate)
            {
                return [.. _attempts];
            }
        }
    }

    public IReadOnlyList<TAttempt> Accepted
    {
        get
        {
            lock (_gate)
            {
                return [.. _accepted];
            }
        }
    }

    public void EnqueueResponse(TKey recipient, TResponse response)
    {
        Argument.IsNotNull(response);
        lock (_gate)
        {
            if (!_scripts.TryGetValue(recipient, out var queue))
            {
                queue = [];
                _scripts.Add(recipient, queue);
            }

            queue.Enqueue(response);
        }
    }

    public ValueTask<TResponse> RecordAsync(TRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<TResponse>(cancellationToken)
                : ValueTask.FromResult(_Record(request));
        }
    }

    public TResponse[]? TryRecordBatch(TRequest[] requests, CancellationToken cancellationToken)
    {
        // Reset must not split a single batch across two tests.
        lock (_gate)
        {
            return cancellationToken.IsCancellationRequested ? null : Array.ConvertAll(requests, _Record);
        }
    }

    private TResponse _Record(TRequest request)
    {
        TResponse? selected = null;
        foreach (var recipient in recipients(request))
        {
            if (!_scripts.TryGetValue(recipient, out var queue))
            {
                continue;
            }

            var next = queue.Dequeue();
            if (queue.Count == 0)
            {
                _scripts.Remove(recipient);
            }

            // One email has one outcome, but every addressed recipient consumes its response.
            if (selected is null || (succeeded(selected) && !succeeded(next)))
            {
                selected = next;
            }
        }

        selected ??= defaultResponse();
        var attempt = createAttempt(request, selected);
        _attempts.Add(attempt);
        if (succeeded(selected))
        {
            _accepted.Add(attempt);
        }

        _changed?.TrySetResult();
        _changed = null;
        return selected;
    }

    public async Task<TAttempt> WaitForAttemptAsync(Func<TAttempt, bool> predicate, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(predicate);
        List<TAttempt> history;
        lock (_gate)
        {
            history = _attempts;
        }

        var index = 0;
        while (true)
        {
            TAttempt? attempt = null;
            Task? changed = null;
            lock (_gate)
            {
                _CheckWait(history, cancellationToken);
                if (index < history.Count)
                {
                    attempt = history[index++];
                }
                else
                {
                    // Subscribe under the same lock as the scan so no send can slip between them.
                    _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = _changed.Task;
                }
            }

            if (changed is not null)
            {
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (attempt is not null && predicate(attempt))
            {
                // Test code runs outside the lock and may itself reset the recorder.
                lock (_gate)
                {
                    _CheckWait(history, cancellationToken);
                    return attempt;
                }
            }
        }
    }

    private void _CheckWait(List<TAttempt> history, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (history != _attempts)
        {
            throw new OperationCanceledException("The recorder was reset.");
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _attempts = [];
            _accepted.Clear();
            _scripts.Clear();
            _changed?.TrySetCanceled();
            _changed = null;
        }
    }
}
