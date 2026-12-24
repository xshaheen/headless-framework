// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: flow policy request, decision, and result envelopes.

/// <summary>Assurance, factor, and freshness criteria demanded by an operation or endpoint.</summary>
[PublicAPI]
public sealed record StepUpRequirement
{
    /// <summary>Minimum authenticator assurance level required.</summary>
    public AssuranceLevel MinimumAssurance { get; init; } = AssuranceLevel.Aal1;

    /// <summary>Specific <c>amr</c> methods required (any one unless <see cref="RequireAllMethods"/> is set).</summary>
    public IReadOnlyList<string> RequiredMethods { get; init; } = [];

    /// <summary>When <see langword="true"/>, every method in <see cref="RequiredMethods"/> must be proved.</summary>
    public bool RequireAllMethods { get; init; }

    /// <summary>
    /// Maximum age since the qualifying factor(s) were last proved (measured from factor proof timestamps, never from
    /// session creation). <see langword="null"/> imposes no recency bound.
    /// </summary>
    public TimeSpan? MaxAge { get; init; }
}

/// <summary>Outcome of evaluating a sign-in or step-up flow policy.</summary>
[PublicAPI]
public enum FlowDecision
{
    /// <summary>The subject or session satisfies the policy.</summary>
    Allowed = 0,

    /// <summary>A second authentication factor (MFA) is required before full access is granted.</summary>
    RequiresMfa = 1,

    /// <summary>Re-authentication or a stronger/fresher factor is required to satisfy the operation's step-up gate.</summary>
    RequiresStepUp = 2,

    /// <summary>The sign-in or operation is denied by policy.</summary>
    Denied = 3,
}

/// <summary>Context evaluated by <see cref="ISignInFlowPolicy"/> and <see cref="IAuthenticationFlowEvaluator"/>.</summary>
[PublicAPI]
public sealed record FlowEvaluationContext
{
    public VerifiedSubject? Subject { get; init; }
    public SessionRecord? Session { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    public string? AccountType { get; init; }
    public StepUpRequirement? Requirement { get; init; }
    public string? TenantId { get; init; }
}

/// <summary>Typed decision returned by <see cref="IAuthenticationFlowEvaluator"/>.</summary>
[PublicAPI]
public sealed record FlowEvaluationResult
{
    public required FlowDecision Decision { get; init; }
    public AssuranceLevel? RequiredAssurance { get; init; }
    public IReadOnlyList<string> RequiredMethods { get; init; } = [];
    public TimeSpan? MaxAge { get; init; }
    public string? Reason { get; init; }

    public bool IsAllowed => Decision == FlowDecision.Allowed;

    public static FlowEvaluationResult Allow() => new() { Decision = FlowDecision.Allowed };

    public static FlowEvaluationResult RequireMfa(
        AssuranceLevel requiredAssurance = AssuranceLevel.Aal2,
        IReadOnlyList<string>? requiredMethods = null,
        string? reason = null
    ) =>
        new()
        {
            Decision = FlowDecision.RequiresMfa,
            RequiredAssurance = requiredAssurance,
            RequiredMethods = requiredMethods ?? [],
            Reason = reason,
        };

    public static FlowEvaluationResult RequireStepUp(
        AssuranceLevel? requiredAssurance = null,
        IReadOnlyList<string>? requiredMethods = null,
        TimeSpan? maxAge = null,
        string? reason = null
    ) =>
        new()
        {
            Decision = FlowDecision.RequiresStepUp,
            RequiredAssurance = requiredAssurance,
            RequiredMethods = requiredMethods ?? [],
            MaxAge = maxAge,
            Reason = reason,
        };

    public static FlowEvaluationResult Deny(string reason) => new() { Decision = FlowDecision.Denied, Reason = reason };
}

/// <summary>
/// Application-pluggable flow policy evaluated after credential verification or before sensitive operations (e.g.,
/// role-based MFA rules, tenant-specific assurance rules, or account-switch checks).
/// </summary>
[PublicAPI]
public interface ISignInFlowPolicy
{
    /// <summary>Evaluates <paramref name="context"/> and returns a flow decision.</summary>
    Task<FlowEvaluationResult> EvaluateAsync(FlowEvaluationContext context, CancellationToken cancellationToken);
}

/// <summary>Application-facing evaluator combining built-in step-up and role-MFA rules with custom policies.</summary>
[PublicAPI]
public interface IAuthenticationFlowEvaluator
{
    /// <summary>Evaluates whether <paramref name="context"/> satisfies all configured flow and step-up policies.</summary>
    Task<FlowEvaluationResult> EvaluateAsync(
        FlowEvaluationContext context,
        CancellationToken cancellationToken = default
    );
}
