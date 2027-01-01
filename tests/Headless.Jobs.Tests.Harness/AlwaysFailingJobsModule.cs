// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;

namespace Tests;

/// <summary>One time-job function that throws on every invocation. State is keyed by job id.</summary>
public sealed class AlwaysFailingJobsModule : IJobsModule
{
    public const string FunctionName = "AlwaysFailing_Sample";

    private static readonly ConcurrentDictionary<Guid, int> _Invocations = new();

    private AlwaysFailingJobsModule() { }

    public static int Invocations(Guid jobId) => _Invocations.GetValueOrDefault(jobId);

    private static Task _RunAsync(Guid jobId)
    {
        _Invocations.AddOrUpdate(jobId, 1, static (_, count) => count + 1);

        throw new InvalidOperationException("The sample job always fails.");
    }

    static void IJobsModule.Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [FunctionName] = new JobFunctionRegistration
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static async (_, context, _) =>
                    {
                        await _RunAsync(context.Id);
                        return Result.Success;
                    },
                    MaxConcurrency = 0,
                    JobType = typeof(AlwaysFailingJob),
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [FunctionName] = new(FunctionName, null, string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class AlwaysFailingJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
