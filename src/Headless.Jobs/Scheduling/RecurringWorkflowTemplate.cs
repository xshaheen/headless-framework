// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Jobs.Managers;

namespace Headless.Jobs;

/// <summary>
/// The stored form of a recurring workflow: every step with its resolved job, payload, and options, so any node can
/// start the workflow without the code that declared it.
/// </summary>
/// <remarks>
/// This is a persisted format. Add only members that keep their default when a workflow does not use them: a default is
/// not written, so existing hashes stay equal and no definition drifts on upgrade.
/// </remarks>
internal sealed record RecurringWorkflowTemplate
{
    public int Version { get; init; } = 1;

    public string? Name { get; init; }

    public TimeSpan? DeadlineDuration { get; init; }

    public required RecurringWorkflowTemplateStep Root { get; init; }

    public static RecurringWorkflowTemplate Create(
        string? name,
        TimeSpan? deadlineDuration,
        TimeJobEntity root,
        IReadOnlyList<PendingStaticCompensation> compensations
    )
    {
        var byStep = new Dictionary<TimeJobEntity, RecurringWorkflowTemplateCompensation>(
            ReferenceEqualityComparer.Instance
        );

        foreach (var (step, descriptor) in compensations)
        {
            byStep.Add(step, RecurringWorkflowTemplateCompensation.From(descriptor));
        }

        return new()
        {
            Name = name,
            DeadlineDuration = deadlineDuration,
            Root = RecurringWorkflowTemplateStep.From(root, byStep),
        };
    }

    public byte[] Serialize()
    {
        return JsonSerializer.SerializeToUtf8Bytes(
            this,
            RecurringWorkflowTemplateJsonContext.Default.RecurringWorkflowTemplate
        );
    }

    public static RecurringWorkflowTemplate Deserialize(byte[] bytes)
    {
        var template = JsonSerializer.Deserialize(
            bytes,
            RecurringWorkflowTemplateJsonContext.Default.RecurringWorkflowTemplate
        ) ?? throw new JsonException("The stored recurring workflow template is empty.");

        return template.Version == 1
            ? template
            : throw new JsonException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The stored recurring workflow template has version {template.Version}, which this host cannot read."
                )
            );
    }

    /// <summary>
    /// Lowercase hexadecimal SHA-256 of the template with each payload replaced by the hash of its canonical JSON, so
    /// hosts that compress or order the same payload differently agree on the value.
    /// </summary>
    public string ComputeHash()
    {
        var canonical = this with { Root = Root.Canonical() };

        return Convert.ToHexStringLower(SHA256.HashData(canonical.Serialize()));
    }

    /// <summary>Builds a fresh job tree and its compensation descriptors. Ids and times are not stamped.</summary>
    public (TimeJobEntity Root, List<PendingStaticCompensation> Compensations) ToGraph()
    {
        var compensations = new List<PendingStaticCompensation>();

        return (Root.ToEntity(compensations), compensations);
    }
}

internal sealed record RecurringWorkflowTemplateStep
{
    public required string Function { get; init; }

    public required string ContractVersion { get; init; }

    public byte[]? Request { get; init; }

    /// <summary>Set only on the hashed form, in place of <see cref="Request"/>.</summary>
    public string? RequestHash { get; init; }

    public int Retries { get; init; }

    public TimeSpan[]? RetryDelays { get; init; }

    public NodeDeathPolicy OnNodeDeath { get; init; }

    public string? Description { get; init; }

    public string? Culture { get; init; }

    public string? UICulture { get; init; }

    public bool IsSystemJob { get; init; }

    public string? CorrelationId { get; init; }

    public string? CausationId { get; init; }

    public RunCondition? RunCondition { get; init; }

    public string? StepName { get; init; }

    public string? ResultName { get; init; }

    public string? ResultVersion { get; init; }

    public string? DecisionPath { get; init; }

    public string[]? DeclaredDecisionPaths { get; init; }

    public JoinPolicy? JoinPolicy { get; init; }

    public long? MaxLatenessTicks { get; init; }

    public RecurringWorkflowTemplateCompensation? Compensation { get; init; }

    public RecurringWorkflowTemplateStep[]? Children { get; init; }

    public static RecurringWorkflowTemplateStep From(
        TimeJobEntity job,
        Dictionary<TimeJobEntity, RecurringWorkflowTemplateCompensation> compensations
    )
    {
        return new()
        {
            Function = job.Function,
            ContractVersion = job.ContractVersion,
            Request = job.Request,
            Retries = job.Retries,
            RetryDelays = job.RetryDelays,
            OnNodeDeath = job.OnNodeDeath,
            Description = job.Description,
            Culture = job.Culture,
            UICulture = job.UICulture,
            IsSystemJob = job.IsSystemJob,
            CorrelationId = job.CorrelationId,
            CausationId = job.CausationId,
            RunCondition = job.RunCondition,
            StepName = job.StepName,
            ResultName = job.ResultName,
            ResultVersion = job.ResultVersion,
            DecisionPath = job.DecisionPath,
            DeclaredDecisionPaths = job.DeclaredDecisionPaths is null ? null : [.. job.DeclaredDecisionPaths],
            JoinPolicy = job.JoinPolicy,
            MaxLatenessTicks = job.MaxLatenessTicks,
            Compensation = compensations.GetValueOrDefault(job),
            Children = job.Children.Count == 0 ? null : [.. job.Children.Select(child => From(child, compensations))],
        };
    }

    public RecurringWorkflowTemplateStep Canonical()
    {
        return this with
        {
            Request = null,
            RequestHash = RecurringWorkflowTemplateHash.Of(Request),
            Compensation = Compensation?.Canonical(),
            Children = Children?.Select(static child => child.Canonical()).ToArray(),
        };
    }

    public TimeJobEntity ToEntity(List<PendingStaticCompensation> compensations)
    {
        var job = new TimeJobEntity
        {
            Function = Function,
            ContractVersion = ContractVersion,
            Request = Request?.ToArray(),
            Retries = Retries,
            RetryDelays = RetryDelays?.ToArray(),
            OnNodeDeath = OnNodeDeath,
            Description = Description,
            Culture = Culture,
            UICulture = UICulture,
            IsSystemJob = IsSystemJob,
            CorrelationId = CorrelationId,
            CausationId = CausationId,
            RunCondition = RunCondition,
            StepName = StepName,
            ResultName = ResultName,
            ResultVersion = ResultVersion,
            DecisionPath = DecisionPath,
            DeclaredDecisionPaths = DeclaredDecisionPaths?.ToArray(),
            JoinPolicy = JoinPolicy,
            MaxLatenessTicks = MaxLatenessTicks,
            HasStaticCompensation = Compensation is not null,
        };

        if (Compensation is not null)
        {
            compensations.Add(new PendingStaticCompensation(job, Compensation.ToDescriptor()));
        }

        foreach (var child in Children ?? [])
        {
            job.Children.Add(child.ToEntity(compensations));
        }

        return job;
    }
}

internal sealed record RecurringWorkflowTemplateCompensation
{
    public required string Function { get; init; }

    public required string ContractVersion { get; init; }

    public byte[]? Request { get; init; }

    /// <summary>Set only on the hashed form, in place of <see cref="Request"/>.</summary>
    public string? RequestHash { get; init; }

    public required string OperationKey { get; init; }

    public bool HasExplicitOperationKey { get; init; }

    public required string RequestDigest { get; init; }

    public int RequestPayloadBytes { get; init; }

    public string? Description { get; init; }

    public int Retries { get; init; }

    public TimeSpan[]? RetryDelays { get; init; }

    public string? Culture { get; init; }

    public string? UICulture { get; init; }

    public long AttemptTimeoutTicks { get; init; }

    public static RecurringWorkflowTemplateCompensation From(JobCompensationDescriptorEntity descriptor)
    {
        return new()
        {
            Function = descriptor.Function,
            ContractVersion = descriptor.ContractVersion,
            Request = descriptor.Request,
            OperationKey = descriptor.OperationKey,
            HasExplicitOperationKey = descriptor.HasExplicitOperationKey,
            RequestDigest = descriptor.RequestDigest,
            RequestPayloadBytes = descriptor.RequestPayloadBytes,
            Description = descriptor.Description,
            Retries = descriptor.Retries,
            RetryDelays = descriptor.RetryDelays,
            Culture = descriptor.Culture,
            UICulture = descriptor.UICulture,
            AttemptTimeoutTicks = descriptor.AttemptTimeoutTicks,
        };
    }

    public RecurringWorkflowTemplateCompensation Canonical()
    {
        return this with { Request = null, RequestHash = RecurringWorkflowTemplateHash.Of(Request) };
    }

    public JobCompensationDescriptorEntity ToDescriptor()
    {
        return new()
        {
            Ordinal = 0,
            IsStatic = true,
            IsArmed = false,
            Function = Function,
            ContractVersion = ContractVersion,
            HasExplicitOperationKey = HasExplicitOperationKey,
            OperationKey = OperationKey,
            Request = Request?.ToArray(),
            RequestDigest = RequestDigest,
            RequestPayloadBytes = RequestPayloadBytes,
            Description = Description,
            Retries = Retries,
            RetryDelays = RetryDelays?.ToArray(),
            Culture = Culture,
            UICulture = UICulture,
            AttemptTimeoutTicks = AttemptTimeoutTicks,
            State = JobCompensationDescriptorState.Pending,
        };
    }
}

internal static class RecurringWorkflowTemplateHash
{
    public static string? Of(byte[]? request)
    {
        if (request is null)
        {
            return null;
        }

        // A payload with no canonical form (not JSON) is hashed as stored.
        return JobsHelper.TryComputeCanonicalRequestHash(request) ?? Convert.ToHexStringLower(SHA256.HashData(request));
    }
}

// Each step nests an object and a list, so the default depth of 64 would refuse chains the workflow builder allows.
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    MaxDepth = (2 * JobWorkflow.MaxStructuralDepth) + 8
)]
[JsonSerializable(typeof(RecurringWorkflowTemplate))]
internal sealed partial class RecurringWorkflowTemplateJsonContext : JsonSerializerContext;
