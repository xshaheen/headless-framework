// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Jobs.Testing.Internal;

/// <summary>
/// Innermost execute middleware installed by <see cref="JobWorkflowTestHarness"/> so stubs replace only the handler
/// invocation inside a real attempt while receiving the real <see cref="JobContext"/> and recording every attempt.
/// </summary>
internal sealed class HarnessExecuteMiddleware(
    HarnessStubRegistry registry,
    HarnessLifecycleHook lifecycleHook,
    TimeProvider timeProvider
) : IJobExecuteMiddleware
{
    public async Task<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(next);

        var jobContext = context.FunctionContext;
        var sequence = registry.NextSequence();
        var startedAt = timeProvider.GetUtcNow();
        var wasStubbed = registry.TryResolve(jobContext, out _);
        Exception? thrown = null;
        Error? returned = null;

        try
        {
            // Always flow into next(cancellationToken) so durable static compensation arming (and BeforeArming /
            // AfterArming crash scripts) runs inside JobsExecutionTaskHandler before invoking the stub or handler.
            var result = await next(cancellationToken).ConfigureAwait(false);

            if (!result.TryGetError(out returned))
            {
                lifecycleHook.CheckCrashAfterEffect(jobContext);
            }

            return result;
        }
        catch (TerminateExecutionException terminate)
            when (terminate.Status is JobStatus.Succeeded or JobStatus.DueDone)
        {
            // Explicit successful termination still represents a completed effect; run CrashAfterEffect before
            // allowing settlement so tests can simulate crashes after explicit Succeeded/DueDone exits too.
            try
            {
                lifecycleHook.CheckCrashAfterEffect(jobContext);
            }
            catch (Exception crashException)
            {
                thrown = crashException;
                throw;
            }

            thrown = terminate;
            throw;
        }
        catch (Exception exception)
        {
            thrown = exception;
            throw;
        }
        finally
        {
            registry.Record(
                sequence,
                new JobWorkflowInvocation
                {
                    JobId = jobContext.Id,
                    WorkflowId = jobContext.WorkflowId,
                    CompensationForStepId = jobContext.CompensationForStepId,
                    FunctionName = jobContext.FunctionName,
                    StepName = jobContext.StepName,
                    ResultName = jobContext.ResultName,
                    ResultVersion = jobContext.ResultVersion,
                    DecisionPath = jobContext.DecisionPath,
                    SelectedDecisionPath =
                        thrown
                            is null
                                or TerminateExecutionException { Status: JobStatus.Succeeded or JobStatus.DueDone }
                        && returned is null
                        && jobContext.AttemptState?.FatalVerdict is null
                            ? jobContext.AttemptState?.SelectedDecisionPath
                            : null,
                    Attempt = context.Attempt,
                    StartedAt = startedAt,
                    CompletedAt = timeProvider.GetUtcNow(),
                    WasStubbed = wasStubbed,
                    Exception = thrown,
                    Error = returned,
                }
            );
        }
    }
}
