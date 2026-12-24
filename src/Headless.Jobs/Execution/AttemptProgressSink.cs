// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;

namespace Headless.Jobs;

/// <summary>
/// Gates one attempt's progress reports on its <see cref="JobAttemptState"/> so an abandoned handler whose attempt
/// timed out cannot overwrite progress while a newer attempt runs.
/// </summary>
internal sealed class AttemptProgressSink(IJobProgressSink inner, JobAttemptState attemptState) : IJobProgressSink
{
    public void Report(JobProgress progress)
    {
        if (attemptState.IsInvalidated)
        {
            return;
        }

        inner.Report(progress);
    }
}
