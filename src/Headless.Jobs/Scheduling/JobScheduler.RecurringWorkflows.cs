// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Jobs.Managers;

namespace Headless.Jobs;

internal sealed partial class JobScheduler
{
    public Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        CancellationToken cancellationToken = default
    ) => ScheduleRecurringAsync(workflow, cronExpression, options: null, cancellationToken);

    public async Task<Guid> ScheduleRecurringAsync(
        JobWorkflow workflow,
        string cronExpression,
        RecurringJobOptions? options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(workflow);
        Argument.IsNotNullOrWhiteSpace(cronExpression);

        var compiled = CompileRecurringWorkflow(workflow, options);
        var root = compiled.Root;
        var (onMissedRun, graceSeconds, onOverlap) = CronCreationPolicies.Resolve(
            root.Function,
            _registrationByName(root.Function),
            options,
            _creationDefaults
        );
        var entity = new CronJobEntity
        {
            Function = root.Function,
            ContractVersion = root.ContractVersion,
            CorrelationId = root.CorrelationId,
            CausationId = root.CausationId,
            Request = root.Request,
            Expression = cronExpression,
            Description = options?.Description,
            TimeZoneId = options?.TimeZoneId,
            SchedulePolicyName = options?.SchedulePolicyName,
            Culture = root.Culture,
            UICulture = root.UICulture,
            Retries = root.Retries,
            RetryDelays = root.RetryDelays,
            OnNodeDeath = root.OnNodeDeath,
            OnMissedRun = onMissedRun,
            MissedRunGraceSeconds = graceSeconds,
            OnOverlap = onOverlap,
            WorkflowTemplate = compiled.Template,
            WorkflowTemplateHash = compiled.Hash,
        };

        var persisted = await _cronJobManager.AddAsync(entity, cancellationToken).ConfigureAwait(false);

        return persisted.Id;
    }

    /// <summary>
    /// Resolves every step of <paramref name="workflow"/> now and stores the result, so any node can start the workflow
    /// without the declaring code, and a workflow that cannot repeat fails here instead of at its first firing.
    /// </summary>
    /// <exception cref="JobValidationException">The workflow or the options cannot describe a recurring workflow.</exception>
    internal CompiledRecurringWorkflow CompileRecurringWorkflow(JobWorkflow workflow, RecurringJobOptions? options)
    {
        if (workflow.Depth > _maxChainDepth)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The job chain has a depth of {workflow.Depth} nodes, which exceeds the configured maximum chain depth of {_maxChainDepth} nodes (on-success and on-failure edges both count toward depth)."
                )
            );
        }

        _EnsureWorkflowBounds(workflow.Root);
        _EnsureRepeatable(workflow, options);

        var compensations = new List<PendingStaticCompensation>();
        var totalCompensationBytes = 0L;
        var root = _BuildChainEntity(workflow.Root, runCondition: null, compensations, ref totalCompensationBytes);

        if (workflow.MaxLateness is { } maxLateness)
        {
            root.MaxLatenessTicks = maxLateness.Ticks;
        }

        var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
            root.Culture ?? options?.Culture,
            root.UICulture ?? options?.UICulture,
            captureAmbient: false
        );
        root.Culture = culture;
        root.UICulture = uiCulture;
        root.CorrelationId ??= options?.CorrelationId;
        root.CausationId ??= options?.CausationId;
        _NormalizeDescendantCultures(root);

        _EnsureSystemScoped(root);
        JobsManager.EnsureValidRecurringWorkflowTree(root);

        var template = RecurringWorkflowTemplate.Create(workflow.Name, workflow.DeadlineDuration, root, compensations);

        return new CompiledRecurringWorkflow(root, template.Serialize(), template.ComputeHash());
    }

    private static void _EnsureRepeatable(JobWorkflow workflow, RecurringJobOptions? options)
    {
        var errors = new List<string>();

        if (workflow.DeadlineAt is not null)
        {
            errors.Add("A recurring workflow cannot have an absolute deadline; use a deadline duration.");
        }

        if (workflow.DeadlineDuration is { } duration)
        {
            JobContract.ValidateWorkflowDeadline(duration, nameof(workflow));
        }

        if (options is { Retries: not null } or { RetryDelays: not null } or { OnNodeDeath: not null })
        {
            errors.Add(
                "A recurring workflow takes retries, retry delays, and node-death policy from each step's own options, not from the recurring options."
            );
        }

        if (workflow.SchedulePolicyName is not null || workflow.Root.Options?.SchedulePolicyName is not null)
        {
            errors.Add("A recurring workflow takes its schedule policy from the recurring options.");
        }

        var pending = new Stack<JobWorkflowNode>();
        pending.Push(workflow.Root);

        while (pending.TryPop(out var node))
        {
            if (node.IsWait)
            {
                errors.Add(
                    "A recurring workflow cannot wait for a signal: every firing would wait for the same signal key."
                );
            }

            if (node.ScheduledAt is not null)
            {
                errors.Add("A recurring workflow step cannot have an absolute scheduled time.");
            }

            foreach (var branch in node.Branches)
            {
                pending.Push(branch);
            }

            foreach (var decisionPath in node.DecisionPaths)
            {
                if (decisionPath.Root is { } pathRoot)
                {
                    pending.Push(pathRoot);
                }
            }

            if (node.OnSuccess is not null)
            {
                pending.Push(node.OnSuccess);
            }

            if (node.OnFailure is not null)
            {
                pending.Push(node.OnFailure);
            }
        }

        if (errors.Count != 0)
        {
            throw new JobValidationException([.. errors.Distinct(StringComparer.Ordinal)]);
        }
    }

    // A firing validates every step's culture, so a bad tag left for then would fail every firing of the definition.
    private static void _NormalizeDescendantCultures(TimeJobEntity root)
    {
        var pending = new Stack<TimeJobEntity>(root.Children);

        while (pending.TryPop(out var job))
        {
            (job.Culture, job.UICulture) = JobCultureValidation.ResolveForSchedule(
                job.Culture,
                job.UICulture,
                captureAmbient: false
            );

            foreach (var child in job.Children)
            {
                pending.Push(child);
            }
        }
    }

    // A firing runs on the scheduler with no caller to take a tenant from, and cron work is system scoped.
    private static void _EnsureSystemScoped(TimeJobEntity root)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var job))
        {
            if (job.TenantId is not null)
            {
                throw new JobValidationException(
                    $"Recurring workflow step '{job.Function}' names a tenant; recurring workflows are system scoped."
                );
            }

            foreach (var child in job.Children)
            {
                pending.Push(child);
            }
        }
    }
}

/// <summary>A recurring workflow resolved for storage: its root step, the template bytes, and their canonical hash.</summary>
internal sealed record CompiledRecurringWorkflow(TimeJobEntity Root, byte[] Template, string Hash);
