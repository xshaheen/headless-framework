// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Jobs;

internal static class JobCausalContext
{
    private static readonly AmbientValue<JobContext> _Current = new();

    internal static JobContext? Current => _Current.Current;

    [MustDisposeResource]
    internal static IDisposable Enter(JobContext context) => _Current.Push(context);
}
