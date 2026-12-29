// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Checks;
using Headless.Hosting;
using Headless.Jobs.Provider;
using Headless.Jobs.Testing.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Headless.Jobs.Testing;

/// <summary>
/// Deterministic in-process test harness for Headless Jobs workflows. Runs the real in-memory scheduler, middleware
/// pipeline, retry pipeline, step results, and checkpoints under a controllable <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class JobWorkflowTestHarness : IAsyncDisposable
{
    private readonly ServiceProvider _serviceProvider;
    private readonly HarnessStubRegistry _stubRegistry;
    private readonly HarnessLifecycleHook _lifecycleHook;
    private readonly IInternalJobManager _internalJobManager;
    private readonly JobsInMemoryPersistenceProvider? _inMemoryProvider;
    private readonly JobFunctionRegistry _functionRegistry;
    private readonly JobsExecutionTaskHandler _taskHandler;
    private readonly JobsExecutionCancellationRegistry _cancellationRegistry;
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    internal JobWorkflowTestHarness(
        ServiceProvider serviceProvider,
        FakeTimeProvider clock,
        HarnessStubRegistry stubRegistry,
        HarnessLifecycleHook lifecycleHook
    )
    {
        _serviceProvider = Argument.IsNotNull(serviceProvider);
        Clock = Argument.IsNotNull(clock);
        _stubRegistry = Argument.IsNotNull(stubRegistry);
        _lifecycleHook = Argument.IsNotNull(lifecycleHook);

        _internalJobManager = _serviceProvider.GetRequiredService<IInternalJobManager>();
        _inMemoryProvider =
            _serviceProvider.GetRequiredService<IJobPersistenceProvider>() as JobsInMemoryPersistenceProvider;
        _functionRegistry = _serviceProvider.GetRequiredService<JobFunctionRegistry>();
        _taskHandler = _serviceProvider.GetRequiredService<JobsExecutionTaskHandler>();
        _cancellationRegistry = _serviceProvider.GetRequiredService<JobsExecutionCancellationRegistry>();
        Scheduler = _serviceProvider.GetRequiredService<IJobScheduler>();
        TimeJobs = _serviceProvider.GetRequiredService<ITimeJobManager>();
        CronJobs = _serviceProvider.GetRequiredService<ICronJobManager>();
        StateObserver = _serviceProvider.GetRequiredService<JobStateObserver>();
        _lifecycleHook.AttachCrashCallback(SimulateCrash);
    }

    /// <summary>Starts building a new <see cref="JobWorkflowTestHarness"/>.</summary>
    public static JobWorkflowTestHarnessBuilder Create() => new();

    /// <summary>Controllable clock used by the in-memory store, leases, and retry pipeline.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>The harness host's service provider.</summary>
    public IServiceProvider Services => _serviceProvider;

    /// <summary>The real <see cref="IJobScheduler"/> facade bound to the in-memory store.</summary>
    public IJobScheduler Scheduler { get; }

    /// <summary>The real <see cref="ITimeJobManager"/> bound to the in-memory store.</summary>
    public ITimeJobManager TimeJobs { get; }

    /// <summary>The real <see cref="ICronJobManager"/> bound to the in-memory store.</summary>
    public ICronJobManager CronJobs { get; }

    /// <summary>Observer recording every committed job status transition.</summary>
    public JobStateObserver StateObserver { get; }

    /// <summary>Chronological snapshot of every recorded attempt invocation.</summary>
    public IReadOnlyList<JobWorkflowInvocation> Invocations => _stubRegistry.Invocations;

    /// <summary>Chronological snapshot of every recorded compensation undo invocation.</summary>
    public IReadOnlyList<JobWorkflowInvocation> CompensationInvocations =>
        [.. _stubRegistry.Invocations.Where(static i => i.IsCompensation)];

    /// <summary>
    /// Returns the chronological sequence of compensation undo function names invoked (optionally scoped to
    /// <paramref name="workflowId"/>), suitable for asserting reverse rollback order.
    /// </summary>
    public IReadOnlyList<string> GetCompensationOrder(Guid? workflowId = null) =>
        [
            .. _stubRegistry
                .Invocations.Where(i => i.IsCompensation && (workflowId is null || i.WorkflowId == workflowId))
                .Select(static i => i.FunctionName),
        ];

    /// <summary>Returns the number of recorded attempts for the step or fan-out group bound to <paramref name="key"/>.</summary>
    public int InvocationCount<T>(JobStepKey<T> key)
    {
        Argument.IsNotNull(key);
        return _stubRegistry.CountByKey(key.Name, key.Version);
    }

    /// <summary>Returns the number of recorded attempts for steps carrying display label <paramref name="label"/>.</summary>
    public int InvocationCount(string label)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        return _stubRegistry.CountByLabel(label);
    }

    /// <summary>Returns the number of recorded attempts for the specific branch carrying <paramref name="label"/> and <paramref name="branchId"/>.</summary>
    public int InvocationCount(string label, Guid branchId)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        return _stubRegistry.CountByLabelAndId(label, branchId);
    }

    /// <summary>Returns the number of recorded attempts for the specific job row <paramref name="jobId"/>.</summary>
    public int InvocationCount(Guid jobId) => _stubRegistry.CountById(jobId);

    /// <summary>Returns the number of recorded attempts for registered function <paramref name="functionName"/>.</summary>
    public int InvocationCountForFunction(string functionName)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        return _stubRegistry.CountByFunction(functionName);
    }

    /// <summary>
    /// Runs the <c>ValidateOnStart</c> options validation and then every startup check registered on the harness
    /// services, as starting a host would, such as the check that each job argument type has JSON metadata. The harness
    /// starts no host, so nothing else runs them.
    /// </summary>
    /// <exception cref="StartupValidationException">Two or more checks failed.</exception>
    /// <exception cref="InvalidOperationException">A single check failed with it, such as missing JSON metadata.</exception>
    /// <exception cref="OptionsValidationException">An option validated on start is invalid.</exception>
    /// <exception cref="ObjectDisposedException">The harness is disposed.</exception>
    public async Task ValidateStartupAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);

        // The order of a real start: the host validates ValidateOnStart options before any lifecycle service.
        foreach (var validator in _serviceProvider.GetServices<IAsyncStartupValidator>())
        {
            await validator.ValidateAsync(cancellationToken).ConfigureAwait(false);
        }

        var runner = new StartupValidationRunner(_serviceProvider.GetServices<IHeadlessStartupValidator>());

        await runner.StartingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears recorded invocations.</summary>
    public void ClearInvocations() => _stubRegistry.ClearInvocations();

    /// <summary>
    /// Stubs the step (or every branch of a typed fan-out group) bound to <paramref name="key"/>. The stub runs inside
    /// the real attempt with the real <see cref="JobContext"/>.
    /// </summary>
    public void Stub<T>(JobStepKey<T> key, Func<JobContext, CancellationToken, ValueTask> handler)
    {
        Argument.IsNotNull(key);
        Argument.IsNotNull(handler);
        _stubRegistry.StubByKey(key.Name, key.Version, handler);
    }

    /// <summary>
    /// Stubs the step (or every branch of a typed fan-out group) bound to <paramref name="key"/> and automatically
    /// calls <see cref="JobContext.SetResult{T}"/> with the returned value.
    /// </summary>
    public void Stub<T>(JobStepKey<T> key, Func<JobContext, CancellationToken, ValueTask<T>> handler)
    {
        Argument.IsNotNull(key);
        Argument.IsNotNull(handler);
        _stubRegistry.StubByKey(key.Name, key.Version, async (context, ct) =>
        {
            var value = await handler(context, ct).ConfigureAwait(false);
            context.SetResult(key, value);
        });
    }

    /// <summary>Stubs any workflow step carrying display label <paramref name="label"/>.</summary>
    public void Stub(string label, Func<JobContext, CancellationToken, ValueTask> handler)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsNotNull(handler);
        _stubRegistry.StubByLabel(label, handler);
    }

    /// <summary>Stubs a specific fan-out branch identified by its display label <paramref name="label"/> and row <paramref name="branchId"/>.</summary>
    public void Stub(string label, Guid branchId, Func<JobContext, CancellationToken, ValueTask> handler)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsNotNull(handler);
        _stubRegistry.StubByLabelAndId(label, branchId, handler);
    }

    /// <summary>Stubs a specific job row by <paramref name="jobId"/>.</summary>
    public void StubById(Guid jobId, Func<JobContext, CancellationToken, ValueTask> handler)
    {
        Argument.IsNotNull(handler);
        _stubRegistry.StubById(jobId, handler);
    }

    /// <summary>Stubs any execution of the registered function <paramref name="functionName"/>.</summary>
    public void StubFunction(string functionName, Func<JobContext, CancellationToken, ValueTask> handler)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsNotNull(handler);
        _stubRegistry.StubByFunction(functionName, handler);
    }

    /// <summary>
    /// Stubs the decider step carrying display label <paramref name="label"/> to select <paramref name="path"/>
    /// inside a real attempt via <see cref="JobContext.Decide(JobDecisionPath)"/>.
    /// </summary>
    public void StubDecision(string label, JobDecisionPath path)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsNotNull(path);
        _stubRegistry.StubByLabel(label, (context, _) =>
        {
            context.Decide(path);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>
    /// Stubs the decider step carrying display label <paramref name="label"/> using <paramref name="selector"/> and
    /// records its returned <see cref="JobDecisionPath"/> via <see cref="JobContext.Decide(JobDecisionPath)"/>.
    /// </summary>
    public void StubDecision(string label, Func<JobContext, CancellationToken, ValueTask<JobDecisionPath>> selector)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsNotNull(selector);
        _stubRegistry.StubByLabel(label, async (context, ct) =>
        {
            var path = await selector(context, ct).ConfigureAwait(false);
            context.Decide(path);
        });
    }

    /// <summary>Stubs the decider job row <paramref name="jobId"/> to select <paramref name="path"/>.</summary>
    public void StubDecisionById(Guid jobId, JobDecisionPath path)
    {
        Argument.IsNotNull(path);
        _stubRegistry.StubById(jobId, (context, _) =>
        {
            context.Decide(path);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Stubs the decider job row <paramref name="jobId"/> using <paramref name="selector"/>.</summary>
    public void StubDecisionById(Guid jobId, Func<JobContext, CancellationToken, ValueTask<JobDecisionPath>> selector)
    {
        Argument.IsNotNull(selector);
        _stubRegistry.StubById(jobId, async (context, ct) =>
        {
            var path = await selector(context, ct).ConfigureAwait(false);
            context.Decide(path);
        });
    }

    /// <summary>Stubs any execution of decider function <paramref name="functionName"/> to select <paramref name="path"/>.</summary>
    public void StubDecisionForFunction(string functionName, JobDecisionPath path)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsNotNull(path);
        _stubRegistry.StubByFunction(functionName, (context, _) =>
        {
            context.Decide(path);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Stubs any execution of decider function <paramref name="functionName"/> using <paramref name="selector"/>.</summary>
    public void StubDecisionForFunction(
        string functionName,
        Func<JobContext, CancellationToken, ValueTask<JobDecisionPath>> selector
    )
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsNotNull(selector);
        _stubRegistry.StubByFunction(functionName, async (context, ct) =>
        {
            var path = await selector(context, ct).ConfigureAwait(false);
            context.Decide(path);
        });
    }

    /// <summary>Removes all registered step stubs.</summary>
    public void ClearStubs() => _stubRegistry.ClearStubs();

    /// <summary>Stubs the step carrying display label <paramref name="label"/> to fail.</summary>
    public void StubFail(string label, string? reason = null, bool permanent = true)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        _stubRegistry.StubByLabel(label, _CreateFailStub(reason, permanent));
    }

    /// <summary>Stubs the step bound to <paramref name="key"/> to fail.</summary>
    public void StubFail<T>(JobStepKey<T> key, string? reason = null, bool permanent = true)
    {
        Argument.IsNotNull(key);
        _stubRegistry.StubByKey(key.Name, key.Version, _CreateFailStub(reason, permanent));
    }

    /// <summary>Stubs job row <paramref name="jobId"/> to fail.</summary>
    public void StubFailById(Guid jobId, string? reason = null, bool permanent = true)
    {
        _stubRegistry.StubById(jobId, _CreateFailStub(reason, permanent));
    }

    /// <summary>Stubs any execution of <paramref name="functionName"/> to fail.</summary>
    public void StubFailFunction(string functionName, string? reason = null, bool permanent = true)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        _stubRegistry.StubByFunction(functionName, _CreateFailStub(reason, permanent));
    }

    private static Func<JobContext, CancellationToken, ValueTask> _CreateFailStub(string? reason, bool permanent)
    {
        var message = reason ?? "Simulated step failure.";
        return (context, _) =>
        {
            if (permanent)
            {
                context.Fail(message);
                return ValueTask.CompletedTask;
            }

            throw new InvalidOperationException(message);
        };
    }

    /// <summary>Scripts a one-shot worker crash immediately BEFORE static compensation arming on the step carrying <paramref name="label"/>.</summary>
    public void CrashBeforeArming(string label, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.BeforeArming,
            jobId: null,
            label,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash immediately BEFORE static compensation arming on job row <paramref name="jobId"/>.</summary>
    public void CrashBeforeArmingById(Guid jobId, int onAttempt = 0)
    {
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.BeforeArming,
            jobId,
            label: null,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash immediately BEFORE static compensation arming on <paramref name="functionName"/>.</summary>
    public void CrashBeforeArmingFunction(string functionName, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.BeforeArming,
            jobId: null,
            label: null,
            functionName,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER static compensation arming commits and BEFORE the step handler runs.</summary>
    public void CrashAfterArming(string label, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterArming,
            jobId: null,
            label,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER static compensation arming commits and BEFORE job row <paramref name="jobId"/> runs.</summary>
    public void CrashAfterArmingById(Guid jobId, int onAttempt = 0)
    {
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterArming,
            jobId,
            label: null,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER static compensation arming commits and BEFORE <paramref name="functionName"/> runs.</summary>
    public void CrashAfterArmingFunction(string functionName, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterArming,
            jobId: null,
            label: null,
            functionName,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER the step's handler finishes its effect and BEFORE terminal settlement commits.</summary>
    public void CrashAfterEffect(string label, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(label);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterEffect,
            jobId: null,
            label,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER job row <paramref name="jobId"/> finishes its effect and BEFORE terminal settlement commits.</summary>
    public void CrashAfterEffectById(Guid jobId, int onAttempt = 0)
    {
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterEffect,
            jobId,
            label: null,
            functionName: null,
            onAttempt
        );
    }

    /// <summary>Scripts a one-shot worker crash AFTER <paramref name="functionName"/> finishes its effect and BEFORE terminal settlement commits.</summary>
    public void CrashAfterEffectFunction(string functionName, int onAttempt = 0)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);
        Argument.IsPositiveOrZero(onAttempt);
        _lifecycleHook.AddCrashScript(
            HarnessLifecycleHook.HarnessCrashPoint.AfterEffect,
            jobId: null,
            label: null,
            functionName,
            onAttempt
        );
    }

    /// <summary>Removes all pending crash scripts.</summary>
    public void ClearCrashScripts() => _lifecycleHook.ClearCrashScripts();

    /// <summary>
    /// Simulates a worker crash mid-attempt: signals lease loss on the running job and aborts the handler without
    /// writing a terminal status, leaving the row <see cref="JobStatus.InProgress"/> (with any already-saved
    /// checkpoints intact) until <see cref="AdvanceClockAsync"/> or <see cref="ReclaimStalledAsync"/> reclaims it.
    /// </summary>
    [DoesNotReturn]
    public void SimulateCrash(JobContext context)
    {
        Argument.IsNotNull(context);
        _cancellationRegistry.TrySignalLeaseLossByJobId(context.Id);
        throw new OperationCanceledException(
            $"Simulated worker crash for job '{context.FunctionName}' ({context.Id:D})."
        );
    }

    /// <summary>
    /// Runs the real in-memory scheduler until no work is due at the current <see cref="Clock"/> instant and every
    /// active execution has either finished or parked on a future retry timer.
    /// </summary>
    /// <param name="maxSteps">Upper bound on scheduler dispatch iterations before failing with <see cref="TimeoutException"/>.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The number of scheduler dispatch iterations that executed work.</returns>
    public async Task<int> RunUntilIdleAsync(int maxSteps = 256, CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsPositive(maxSteps);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        return await _RunUntilIdleCoreAsync(maxSteps, linked.Token).ConfigureAwait(false);
    }

    private async Task<int> _RunUntilIdleCoreAsync(int maxSteps, CancellationToken token)
    {
        var steps = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();

            // Wait for any already-running executions that are not parked on a future retry timer to settle.
            await _lifecycleHook
                .WaitForActiveProgressToSettleAsync(() => Clock.GetUtcNow(), token)
                .ConfigureAwait(false);

            var isDue = false;
            var (_, dueFunctions) = await _internalJobManager.GetNextJobs(token).ConfigureAwait(false);
            if (dueFunctions.Length == 0)
            {
                dueFunctions = await _internalJobManager.RunTimedOutTickers(token).ConfigureAwait(false);
                isDue = dueFunctions.Length > 0;
            }

            if (dueFunctions.Length == 0)
            {
                return steps;
            }

            steps++;
            if (steps > maxSteps)
            {
                await _internalJobManager
                    .ReleaseAcquiredResources(dueFunctions, CancellationToken.None)
                    .ConfigureAwait(false);
                throw new TimeoutException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"JobWorkflowTestHarness did not reach idle within {maxSteps} scheduler steps."
                    )
                );
            }

            JobExecutionState[] started;
            try
            {
                started = await _internalJobManager.SetTickersInProgress(dueFunctions, token).ConfigureAwait(false);
            }
            catch
            {
                await _internalJobManager
                    .ReleaseAcquiredResources(dueFunctions, CancellationToken.None)
                    .ConfigureAwait(false);
                throw;
            }

            foreach (var job in started)
            {
                JobsExecutionContext.CacheFunctionReferences(job, _functionRegistry);
                _lifecycleHook.BeginTrackExecution(job.JobId);
                try
                {
                    var executionTask = _taskHandler.ExecuteTaskAsync(job, isDue, _disposeCts.Token);
                    _lifecycleHook.AttachExecutionTask(job.JobId, executionTask);
                }
                catch
                {
                    _lifecycleHook.CancelPendingExecution(job.JobId);
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// Advances <see cref="Clock"/> by <paramref name="delta"/>, stepping chronologically through intermediate due
    /// times, retry timers, and lease expirations so multi-step retry schedules stay aligned with their intended
    /// instants, running stalled-lease reclamation and optionally draining all newly due work via
    /// <see cref="RunUntilIdleAsync"/>.
    /// </summary>
    public async Task<int> AdvanceClockAsync(
        TimeSpan delta,
        bool runUntilIdle = true,
        int maxSteps = 256,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsGreaterThanOrEqualTo(delta, TimeSpan.Zero);
        Argument.IsPositive(maxSteps);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var token = linked.Token;

        var targetTime = Clock.GetUtcNow() + delta;
        var totalSteps = 0;

        // Drain any work already due at the starting instant before stepping the clock forward so immediate jobs and
        // their retry schedules run at their true starting timestamps rather than being shifted to the end of delta.
        await _lifecycleHook.WaitForActiveProgressToSettleAsync(() => Clock.GetUtcNow(), token).ConfigureAwait(false);
        await _internalJobManager.ReclaimStalledResources(token).ConfigureAwait(false);
        await _internalJobManager.SweepExpiredDispatchGraceAsync(token).ConfigureAwait(false);
        if (runUntilIdle)
        {
            totalSteps += await _RunUntilIdleCoreAsync(maxSteps, token).ConfigureAwait(false);
        }

        if (delta == TimeSpan.Zero)
        {
            return totalSteps;
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();

            var now = Clock.GetUtcNow();
            if (now >= targetTime)
            {
                return totalSteps;
            }

            var nextDeadline = _GetNextDeadline(now, includeScheduledWork: runUntilIdle);
            var stepTo = nextDeadline is { } earliest && earliest < targetTime ? earliest : targetTime;

            Clock.Advance(stepTo - now);

            // Wait for any in-process retry or lease-renewal timer awakened by this step to make progress before
            // reclaiming or claiming newly due work.
            await _lifecycleHook
                .WaitForActiveProgressToSettleAsync(() => Clock.GetUtcNow(), token)
                .ConfigureAwait(false);

            await _internalJobManager.ReclaimStalledResources(token).ConfigureAwait(false);
            await _internalJobManager.SweepExpiredDispatchGraceAsync(token).ConfigureAwait(false);

            if (runUntilIdle)
            {
                var remainingSteps = Math.Max(0, maxSteps - totalSteps);
                totalSteps += await _RunUntilIdleCoreAsync(remainingSteps, token).ConfigureAwait(false);
            }
        }
    }

    private DateTimeOffset? _GetNextDeadline(DateTimeOffset now, bool includeScheduledWork)
    {
        var earliest = _lifecycleHook.GetNextTimerWakeAt(now);

        if (includeScheduledWork && _inMemoryProvider is not null)
        {
            var storeDeadline = _inMemoryProvider.GetNextScheduledDeadline(now);
            if (storeDeadline is { } candidate && (earliest is null || candidate < earliest.Value))
            {
                earliest = candidate;
            }
        }

        return earliest;
    }

    /// <summary>Runs stalled-lease reclamation at the current <see cref="Clock"/> instant.</summary>
    /// <exception cref="JobReclaimException">A step failed, or was cancelled after rows moved.</exception>
    public Task<JobReclaimCounts> ReclaimStalledAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);
        return _internalJobManager.ReclaimStalledResources(cancellationToken);
    }

    /// <summary>Runs the workflow dispatch-grace expiry sweep at the current <see cref="Clock"/> instant.</summary>
    public Task<int> SweepExpiredDispatchGraceAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);
        return _internalJobManager.SweepExpiredDispatchGraceAsync(cancellationToken);
    }

    /// <summary>Resets failed undo jobs in place and returns a <see cref="JobWorkflowStatus.CompensationFailed"/> workflow to <see cref="JobWorkflowStatus.Compensating"/>.</summary>
    public Task<bool> ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.ResumeCompensationAsync(workflowId, repair, cancellationToken);
    }

    /// <summary>Waives a single failed undo job on a <see cref="JobWorkflowStatus.CompensationFailed"/> workflow.</summary>
    public Task<bool> SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.SkipCompensationAsync(workflowId, compensationJobId, repair, cancellationToken);
    }

    /// <summary>Accepts outstanding rollback risk and marks a <see cref="JobWorkflowStatus.CompensationFailed"/> workflow as <see cref="JobWorkflowStatus.Resolved"/>.</summary>
    public Task<bool> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.ResolveWorkflowAsync(workflowId, repair, cancellationToken);
    }

    /// <summary>Reopens an eligible <see cref="JobWorkflowStatus.Failed"/> workflow for forward retry.</summary>
    public Task<bool> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.RetryWorkflowAsync(workflowId, repair, cancellationToken);
    }

    /// <summary>Reads append-only workflow lifecycle events in ascending revision order.</summary>
    public Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision = null,
        int limit = 100,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.GetWorkflowEventsAsync(workflowId, afterRevision, limit, cancellationToken);
    }

    /// <summary>Reads compensation descriptors and linked undo job status for workflow <paramref name="workflowId"/>.</summary>
    public Task<IReadOnlyList<JobWorkflowCompensationItem>> GetWorkflowCompensationsAsync(
        Guid workflowId,
        bool failedOnly = false,
        int limit = 200,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        var provider = _serviceProvider.GetRequiredService<IJobPersistenceProvider>();
        return provider.GetWorkflowCompensationsAsync(
            workflowId,
            failedOnly,
            limit,
            cancellationToken: cancellationToken
        );
    }

    /// <summary>Reads the current durable state of workflow <paramref name="workflowId"/>.</summary>
    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);
        return Scheduler.GetWorkflowAsync(workflowId, cancellationToken);
    }

    /// <summary>Reads one stored <see cref="TimeJobEntity"/> by <paramref name="jobId"/>.</summary>
    public async Task<TimeJobEntity?> GetTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(_disposed, this);
        var provider = _serviceProvider.GetRequiredService<IJobPersistenceProvider>();
        return await provider.GetTimeJobByIdAsync(jobId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the persisted <see cref="JobDecisionPath"/> selected by decider job <paramref name="jobId"/>, or
    /// <see langword="null"/> when no decision has been persisted on that row.
    /// </summary>
    public async Task<JobDecisionPath?> GetSelectedDecisionAsync(
        Guid jobId,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        var job = await GetTimeJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        return job?.SelectedDecisionPath is { } selected ? new JobDecisionPath(selected) : null;
    }

    /// <summary>
    /// Reads the persisted <see cref="JobDecisionPath"/> selected by the uniquely labeled decider step
    /// <paramref name="label"/> in workflow <paramref name="workflowId"/>, or <see langword="null"/> when not set.
    /// </summary>
    public async Task<JobDecisionPath?> GetSelectedDecisionAsync(
        Guid workflowId,
        string label,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsNotNullOrWhiteSpace(label);

        var steps = await GetWorkflowStepsAsync(workflowId, cancellationToken).ConfigureAwait(false);
        TimeJobEntity? match = null;
        foreach (var step in steps)
        {
            if (!string.Equals(step.StepName, label, StringComparison.Ordinal))
            {
                continue;
            }

            if (match is not null)
            {
                throw new InvalidOperationException(
                    $"Workflow '{workflowId:D}' has multiple steps with label '{label}'; use GetSelectedDecisionAsync(Guid jobId)."
                );
            }

            match = step;
        }

        return match?.SelectedDecisionPath is { } selected ? new JobDecisionPath(selected) : null;
    }

    /// <summary>
    /// Returns all non-internal <see cref="JobStatus.Skipped"/> steps belonging to workflow
    /// <paramref name="workflowId"/>, ordered by ID, with each row's <see cref="TimeJobEntity.SkippedReason"/>
    /// populated and <see cref="TimeJobEntity.DecisionPath"/> set for decision path roots (or
    /// <see langword="null"/> for deeper descendants).
    /// </summary>
    public async Task<IReadOnlyList<TimeJobEntity>> GetSkippedWorkflowStepsAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        var steps = await GetWorkflowStepsAsync(workflowId, cancellationToken).ConfigureAwait(false);
        return [.. steps.Where(static step => step.Status == JobStatus.Skipped)];
    }

    /// <summary>Returns all non-internal step rows belonging to workflow <paramref name="workflowId"/>, ordered by ID.</summary>
    public async Task<IReadOnlyList<TimeJobEntity>> GetWorkflowStepsAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        var provider = _serviceProvider.GetRequiredService<IJobPersistenceProvider>();
        var roots = await provider
            .GetTimeJobsAsync(
                x => x.WorkflowId == workflowId && x.Function != JobContract.WorkflowCompletionFunction,
                cancellationToken
            )
            .ConfigureAwait(false);
        var seen = new HashSet<Guid>();
        var flattened = new List<TimeJobEntity>();
        var pending = new Stack<TimeJobEntity>(roots);
        while (pending.TryPop(out var node))
        {
            if (JobContract.IsWorkflowCompletionFunction(node.Function) || !seen.Add(node.Id))
            {
                continue;
            }

            flattened.Add(node);
            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        flattened.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return flattened;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _disposeCts.CancelAsync().ConfigureAwait(false);

        var active = _lifecycleHook.SnapshotActiveTasks();
        if (active.Length > 0)
        {
#pragma warning disable ERP022 // Disposal awaits cancelled harness tasks; individual task faults are already observed by JobsExecutionTaskHandler.
            try
            {
                await Task.WhenAll(active).ConfigureAwait(false);
            }
            catch
            {
                // ignored during harness teardown
            }
#pragma warning restore ERP022
        }

        _disposeCts.Dispose();
        await _serviceProvider.DisposeAsync().ConfigureAwait(false);
    }
}
