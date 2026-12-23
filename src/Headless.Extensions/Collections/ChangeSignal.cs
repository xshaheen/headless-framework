// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Collections;

// Subscribe and detach under the owner's state lock so no change can slip past a reader.
internal sealed class ChangeSignal
{
    private TaskCompletionSource<long>? _pending;

    public Task<long> Subscribe()
    {
        // Only allocate when there are readers. A writer must never run their continuations inline.
        _pending ??= new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _pending.Task;
    }

    // The writer can release the lock before waking this group of readers.
    public TaskCompletionSource<long>? Detach()
    {
        var pending = _pending;
        _pending = null;
        return pending;
    }
}
