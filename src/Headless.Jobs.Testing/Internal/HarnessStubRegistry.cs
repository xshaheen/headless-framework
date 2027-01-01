// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Primitives;

namespace Headless.Jobs.Testing.Internal;

internal sealed class HarnessStubRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<
        (string Label, Guid BranchId),
        Func<JobContext, CancellationToken, ValueTask<Result>>
    > _byLabelAndId = [];
    private readonly Dictionary<Guid, Func<JobContext, CancellationToken, ValueTask<Result>>> _byJobId = [];
    private readonly Dictionary<
        (string Name, string Version),
        Func<JobContext, CancellationToken, ValueTask<Result>>
    > _byKey = [];
    private readonly Dictionary<string, Func<JobContext, CancellationToken, ValueTask<Result>>> _byLabel =
    [
        with(StringComparer.Ordinal),
    ];
    private readonly Dictionary<string, Func<JobContext, CancellationToken, ValueTask<Result>>> _byFunction =
    [
        with(StringComparer.Ordinal),
    ];
    private readonly List<(long Sequence, JobWorkflowInvocation Invocation)> _invocations = [];
    private long _nextSequence;

    public IReadOnlyList<JobWorkflowInvocation> Invocations
    {
        get
        {
            lock (_gate)
            {
                return
                [
                    .. _invocations.OrderBy(static entry => entry.Sequence).Select(static entry => entry.Invocation),
                ];
            }
        }
    }

    public long NextSequence() => Interlocked.Increment(ref _nextSequence);

    public void StubByKey(string name, string version, Func<JobContext, CancellationToken, ValueTask<Result>> handler)
    {
        lock (_gate)
        {
            _byKey[(name, version)] = handler;
        }
    }

    public void StubByLabel(string label, Func<JobContext, CancellationToken, ValueTask<Result>> handler)
    {
        lock (_gate)
        {
            _byLabel[label] = handler;
        }
    }

    public void StubByLabelAndId(
        string label,
        Guid branchId,
        Func<JobContext, CancellationToken, ValueTask<Result>> handler
    )
    {
        lock (_gate)
        {
            _byLabelAndId[(label, branchId)] = handler;
        }
    }

    public void StubById(Guid jobId, Func<JobContext, CancellationToken, ValueTask<Result>> handler)
    {
        lock (_gate)
        {
            _byJobId[jobId] = handler;
        }
    }

    public void StubByFunction(string functionName, Func<JobContext, CancellationToken, ValueTask<Result>> handler)
    {
        lock (_gate)
        {
            _byFunction[functionName] = handler;
        }
    }

    public void ClearStubs()
    {
        lock (_gate)
        {
            _byLabelAndId.Clear();
            _byJobId.Clear();
            _byKey.Clear();
            _byLabel.Clear();
            _byFunction.Clear();
        }
    }

    public void ClearInvocations()
    {
        lock (_gate)
        {
            _invocations.Clear();
        }
    }

    public bool TryResolve(JobContext context, out Func<JobContext, CancellationToken, ValueTask<Result>> handler)
    {
        lock (_gate)
        {
            if (
                !context.IsCompensationJob
                && context.StepName is { } label
                && _byLabelAndId.TryGetValue((label, context.Id), out handler!)
            )
            {
                return true;
            }

            if (_byJobId.TryGetValue(context.Id, out handler!))
            {
                return true;
            }

            if (
                !context.IsCompensationJob
                && context.ResultName is { } resultName
                && context.ResultVersion is { } resultVersion
                && _byKey.TryGetValue((resultName, resultVersion), out handler!)
            )
            {
                return true;
            }

            if (
                !context.IsCompensationJob
                && context.StepName is { } stepLabel
                && _byLabel.TryGetValue(stepLabel, out handler!)
            )
            {
                return true;
            }

            if (_byFunction.TryGetValue(context.FunctionName, out handler!))
            {
                return true;
            }

            handler = null!;
            return false;
        }
    }

    public void Record(long sequence, JobWorkflowInvocation invocation)
    {
        Argument.IsNotNull(invocation);

        lock (_gate)
        {
            _invocations.Add((sequence, invocation));
        }
    }

    public int CountByKey(string name, string version)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (_, invocation) in _invocations)
            {
                if (
                    invocation.CompensationForStepId is null
                    && string.Equals(invocation.ResultName, name, StringComparison.Ordinal)
                    && string.Equals(invocation.ResultVersion, version, StringComparison.Ordinal)
                )
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int CountByLabel(string label)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (_, invocation) in _invocations)
            {
                if (
                    invocation.CompensationForStepId is null
                    && string.Equals(invocation.StepName, label, StringComparison.Ordinal)
                )
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int CountByLabelAndId(string label, Guid branchId)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (_, invocation) in _invocations)
            {
                if (
                    invocation.CompensationForStepId is null
                    && invocation.JobId == branchId
                    && string.Equals(invocation.StepName, label, StringComparison.Ordinal)
                )
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int CountById(Guid jobId)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (_, invocation) in _invocations)
            {
                if (invocation.JobId == jobId)
                {
                    count++;
                }
            }

            return count;
        }
    }

    public int CountByFunction(string functionName)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (_, invocation) in _invocations)
            {
                if (string.Equals(invocation.FunctionName, functionName, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            return count;
        }
    }
}
