// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Authors options for ordinary one-shot jobs without resolving inherited policies.</summary>
/// <remarks>
/// Supports sequential reuse; concurrent mutation is not supported. Retry arrays are copied when supplied and
/// on every <see cref="Build"/>. Building does not validate options or accept a job for execution.
/// </remarks>
public sealed class JobOptionsBuilder
{
    private int? _retries;
    private TimeSpan[]? _retryDelays;
    private NodeDeathPolicy? _onNodeDeath;
    private string? _correlationId;
    private string? _causationId;
    private string? _description;
    private string? _tenantId;
    private string? _culture;
    private string? _uiCulture;
    private bool _isSystemJob;
    private string? _idempotencyKey;
    private TimeSpan? _idempotencyTtl;
    private TimeSpan? _maxLateness;
    private bool _disableMaxLateness;
    private string? _schedulePolicyName;
    private SchedulePolicyViolationAction _schedulePolicyViolationAction;

    /// <summary>Creates an empty builder that preserves the canonical options defaults.</summary>
    public JobOptionsBuilder() { }

    /// <summary>Sets durable retries; zero disables retries and null restores inheritance.</summary>
    public JobOptionsBuilder WithRetries(int? retries)
    {
        _retries = retries;
        return this;
    }

    /// <summary>
    /// Copies the delay before each retry; <see langword="null"/> inherits the policy's flattened delays at schedule
    /// time, and an empty array clears per-row overrides so retries defer to the job's failure policy delays at
    /// execution time (pass <see cref="TimeSpan.Zero"/> for immediate retries).
    /// </summary>
    public JobOptionsBuilder WithRetryDelays(params TimeSpan[]? retryDelays)
    {
        _retryDelays = retryDelays?.ToArray();
        return this;
    }

    /// <summary>Sets the node-death policy; null restores inheritance.</summary>
    public JobOptionsBuilder WithNodeDeathPolicy(NodeDeathPolicy? policy)
    {
        _onNodeDeath = policy;
        return this;
    }

    /// <summary>Sets business correlation; null restores the scheduler's default correlation behavior.</summary>
    public JobOptionsBuilder WithCorrelationId(string? correlationId)
    {
        _correlationId = correlationId;
        return this;
    }

    /// <summary>Sets the immediate business cause; null restores the scheduler's default causation behavior.</summary>
    public JobOptionsBuilder WithCausationId(string? causationId)
    {
        _causationId = causationId;
        return this;
    }

    /// <summary>Sets the operational description; null removes the explicit description.</summary>
    public JobOptionsBuilder WithDescription(string? description)
    {
        _description = description;
        return this;
    }

    /// <summary>Sets the explicit tenant; null defers to configured ambient tenant capture.</summary>
    public JobOptionsBuilder WithTenantId(string? tenantId)
    {
        _tenantId = tenantId;
        return this;
    }

    /// <summary>
    /// Sets explicit culture overrides for this job; passing <see langword="null"/> for both removes the override.
    /// When <paramref name="culture"/> is set and <paramref name="uiCulture"/> is <see langword="null"/>, both
    /// formatting and UI culture use <paramref name="culture"/>.
    /// </summary>
    public JobOptionsBuilder WithCulture(string? culture, string? uiCulture = null)
    {
        _culture = culture;
        _uiCulture = uiCulture;
        return this;
    }

    /// <summary>Asserts deliberate system scope; this assertion remains set across builder reuse.</summary>
    /// <remarks>The existing scheduling path rejects conflicts with explicit or ambient tenants.</remarks>
    public JobOptionsBuilder AsSystemJob()
    {
        _isSystemJob = true;
        return this;
    }

    /// <summary>
    /// Opens an enqueue idempotency window; a repeat enqueue with the same resolved identity inside the window
    /// returns the first call's job ID without inserting a second job. Null clears the window.
    /// </summary>
    /// <remarks>Applies to one-shot enqueue/schedule calls only; keyed, recurring, and chain scheduling reject it.</remarks>
    public JobOptionsBuilder WithIdempotencyKey(string? idempotencyKey)
    {
        _idempotencyKey = idempotencyKey;
        return this;
    }

    /// <summary>Lifetime of the idempotency window; required with a key and bounded to 1 second through 30 days.</summary>
    public JobOptionsBuilder WithIdempotencyTtl(TimeSpan? idempotencyTtl)
    {
        _idempotencyTtl = idempotencyTtl;
        return this;
    }

    /// <summary>
    /// Sets how long past its due time the first attempt may still start; null inherits the host's per-job policy.
    /// </summary>
    public JobOptionsBuilder WithMaxLateness(TimeSpan? maxLateness)
    {
        _maxLateness = maxLateness;
        _disableMaxLateness = false;
        return this;
    }

    /// <summary>Removes any maximum lateness this call would inherit from a host policy.</summary>
    public JobOptionsBuilder WithoutMaxLateness()
    {
        _maxLateness = null;
        _disableMaxLateness = true;
        return this;
    }

    /// <summary>Admits the due time against the stored schedule policy <paramref name="policyName"/>.</summary>
    public JobOptionsBuilder WithSchedulePolicy(
        string? policyName,
        SchedulePolicyViolationAction violationAction = SchedulePolicyViolationAction.Reject
    )
    {
        _schedulePolicyName = policyName;
        _schedulePolicyViolationAction = violationAction;
        return this;
    }

    /// <summary>Creates an independent options snapshot, leaving this builder available for sequential reuse.</summary>
    /// <returns>The canonical options record with its own retry array, when supplied.</returns>
    public JobOptions Build() =>
        new()
        {
            Retries = _retries,
            RetryDelays = _retryDelays?.ToArray(),
            OnNodeDeath = _onNodeDeath,
            CorrelationId = _correlationId,
            CausationId = _causationId,
            Description = _description,
            TenantId = _tenantId,
            Culture = _culture,
            UICulture = _uiCulture,
            IsSystemJob = _isSystemJob,
            IdempotencyKey = _idempotencyKey,
            IdempotencyTtl = _idempotencyTtl,
            MaxLateness = _maxLateness,
            DisableMaxLateness = _disableMaxLateness,
            SchedulePolicyName = _schedulePolicyName,
            SchedulePolicyViolationAction = _schedulePolicyViolationAction,
        };
}
