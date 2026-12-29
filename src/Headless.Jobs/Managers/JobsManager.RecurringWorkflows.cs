// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Managers;

internal partial class JobsManager
{
    /// <summary>Applies the graph rules an enqueued workflow passes, so a bad recurring workflow fails when declared.</summary>
    internal static void EnsureValidRecurringWorkflowTree(TimeJobEntity root)
    {
        _RejectReservedWorkflowFieldsOnTree(root, allowStepMetadata: true);
        _EnsureValidRetries(root);
        _EnsureValidJoinGroups(root);
    }

    // An update never rewrites a workflow: the template is carried from the stored definition, and a change to the
    // columns that mirror its root step is refused, because a firing reads the template and would ignore it.
    private static JobValidationException? _CarryWorkflowTemplate(CronJobEntity current, CronJobEntity incoming)
    {
        if (current.WorkflowTemplate is null)
        {
            incoming.WorkflowTemplate = null;
            incoming.WorkflowTemplateHash = null;
            return null;
        }

        if (
            !string.Equals(current.Function, incoming.Function, StringComparison.Ordinal)
            || !string.Equals(current.ContractVersion, incoming.ContractVersion, StringComparison.Ordinal)
            || !(current.Request ?? []).AsSpan().SequenceEqual(incoming.Request ?? [])
            || current.Retries != incoming.Retries
            || !(current.RetryDelays ?? []).AsSpan().SequenceEqual(incoming.RetryDelays ?? [])
            || current.OnNodeDeath != incoming.OnNodeDeath
            || !string.Equals(current.Culture, incoming.Culture, StringComparison.Ordinal)
            || !string.Equals(current.UICulture, incoming.UICulture, StringComparison.Ordinal)
        )
        {
            return new JobValidationException(
                $"Recurring workflow definition '{current.Id}' takes its job, payload, culture, and retry settings from its workflow; declare the workflow again to change them."
            );
        }

        incoming.WorkflowTemplate = current.WorkflowTemplate;
        incoming.WorkflowTemplateHash = current.WorkflowTemplateHash;
        return null;
    }

    /// <summary>
    /// Builds the rows of one firing of a recurring workflow definition.
    /// </summary>
    /// <param name="definition">The definition that fires.</param>
    /// <param name="template">The definition's deserialized template.</param>
    /// <param name="rootDueAt">When the root step is due, or <see langword="null"/> for the store's current instant.</param>
    /// <param name="now">This node's instant, stamped as the creation time.</param>
    /// <param name="traceParent">The trace context of the firing.</param>
    /// <param name="guidGenerator">Generates the row ids.</param>
    /// <param name="retentionSeconds">How long the final workflow is kept.</param>
    internal static RecurringWorkflowRun AssembleRecurringWorkflow(
        CronJobEntity definition,
        RecurringWorkflowTemplate template,
        DateTimeOffset? rootDueAt,
        DateTimeOffset now,
        string? traceParent,
        IGuidGenerator guidGenerator,
        int? retentionSeconds
    )
    {
        var (root, compensations) = template.ToGraph();
        var workflowId = guidGenerator.Create();
        var pending = new Stack<(TimeJobEntity Job, Guid? ParentId)>();
        pending.Push((root, null));

        while (pending.TryPop(out var current))
        {
            var (job, parentId) = current;
            job.Id = parentId is null ? workflowId : guidGenerator.Create();
            job.WorkflowId = workflowId;
            job.ParentId = parentId;
            job.TraceParent = traceParent;
            job.CreatedAt = now;
            job.UpdatedAt = now;

            if (parentId is null)
            {
                job.CorrelationId ??= definition.CorrelationId ?? workflowId.ToString("D");
                job.CausationId ??= definition.CausationId;
            }
            else
            {
                job.CorrelationId = root.CorrelationId;
                job.CausationId = parentId.Value.ToString("D");
            }

            foreach (var child in job.Children)
            {
                pending.Push((child, job.Id));
            }
        }

        // Steps declare only their own culture; the rest run in the definition's, as an enqueued workflow's steps run in
        // the culture of its scheduling call.
        if (!root.IsSystemJob && root.Culture is null && root.UICulture is null)
        {
            root.Culture = definition.Culture;
            root.UICulture = definition.UICulture;
        }

        var steps = new Stack<TimeJobEntity>(root.Children);

        while (steps.TryPop(out var step))
        {
            _ResolveDescendantCulture(step, root.Culture, root.UICulture);

            foreach (var child in step.Children)
            {
                steps.Push(child);
            }
        }

        var dueTimes = new RelativeDueTimes();
        root.ScheduledAt = rootDueAt?.ToUniversalTime();
        _ResolveRootDueTime(root, TimeSpan.Zero, dueTimes);
        _LinkJoinGroups(root, TimeSpan.Zero, dueTimes);

        var descriptors = new List<JobCompensationDescriptorEntity>(compensations.Count);

        foreach (var (step, descriptor) in compensations)
        {
            descriptor.Id = guidGenerator.Create();
            descriptor.WorkflowId = workflowId;
            descriptor.StepId = step.Id;
            descriptor.Culture ??= step.Culture;
            descriptor.UICulture ??= step.UICulture;
            descriptor.CreatedAt = now;
            descriptors.Add(descriptor);
        }

        var completionJob = _CreateWorkflowCompletionJob(root, guidGenerator.Create(), traceParent, now);

        if (completionJob.ScheduledAt is null)
        {
            dueTimes.Add(completionJob.Id, TimeSpan.Zero);
        }

        var instance = new JobWorkflowInstanceEntity
        {
            Id = workflowId,
            CronJobId = definition.Id,
            Name = template.Name ?? root.Function,
            RootFunction = root.Function,
            Status = JobWorkflowStatus.Running,
            Revision = 1,
            CorrelationId = root.CorrelationId,
            RetentionSeconds = retentionSeconds,
            CreatedAt = now,
        };

        return new RecurringWorkflowRun
        {
            Instance = instance,
            Root = root,
            CompletionJob = completionJob,
            CompensationDescriptors = descriptors,
            DeadlineDuration = template.DeadlineDuration,
            Seeder = dueTimes.Seeder,
        };
    }

    private static TimeJobEntity _CreateWorkflowCompletionJob(
        TimeJobEntity root,
        Guid id,
        string? traceParent,
        DateTimeOffset now
    )
    {
        return new TimeJobEntity
        {
            Id = id,
            Function = JobContract.WorkflowCompletionFunction,
            ContractVersion = JobContract.InitialVersion,
            WorkflowId = root.WorkflowId,
            TenantId = root.TenantId,
            Culture = root.Culture,
            UICulture = root.UICulture,
            CorrelationId = root.CorrelationId,
            TraceParent = traceParent,
            ParentId = null,
            OnNodeDeath = NodeDeathPolicy.Retry,
            Retries = 0,
            CreatedAt = now,
            UpdatedAt = now,
            ScheduledAt = root.ScheduledAt,
        };
    }
}
