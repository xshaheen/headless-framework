// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Instrumentation;
using Headless.Reliability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

internal static class JobFunctionRegistryBuilder
{
    public static JobFunctionRegistry Build(
        IReadOnlyCollection<KeyValuePair<string, JobFunctionRegistration>> functions,
        IReadOnlyCollection<KeyValuePair<string, (string, Type)>> requestTypes,
        IReadOnlyCollection<KeyValuePair<string, JobFunctionDescriptor>> descriptors,
        IConfiguration? configuration = null
    )
    {
        var mismatchedNames = descriptors
            .Where(entry => !string.Equals(entry.Key, entry.Value.FunctionName, StringComparison.Ordinal))
            .Select(entry => $"'{entry.Key}' maps descriptor '{entry.Value.FunctionName}'")
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (mismatchedNames.Length != 0)
        {
            throw new InvalidOperationException(
                $"Ambiguous Jobs contract registrations: {string.Join(", ", mismatchedNames)}."
            );
        }

        var generatedDescriptorNames = descriptors.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        // Keeps the first entry for a name and never throws: a duplicate name is rejected by the checks and the
        // frozen-map build below, not by this lookup.
        var requestTypesByName = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var requestTypeEntry in requestTypes)
        {
            requestTypesByName.TryAdd(requestTypeEntry.Key, requestTypeEntry.Value.Item2);
        }

        var effectiveDescriptors = descriptors
            .Concat(
                functions
                    .Where(entry => !generatedDescriptorNames.Contains(entry.Key))
                    .Select(entry =>
                    {
                        var requestType = requestTypesByName.GetValueOrDefault(entry.Key);
                        var registration = entry.Value;
                        return new KeyValuePair<string, JobFunctionDescriptor>(
                            entry.Key,
                            new(
                                entry.Key,
                                requestType,
                                registration.CronExpression,
                                registration.Priority,
                                registration.MaxConcurrency
                            )
                        );
                    })
            )
            .ToArray();

        var duplicateFunctionNames = functions
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any())
            .Select(group => group.Key)
            .Concat(
                effectiveDescriptors
                    .GroupBy(entry => entry.Key, StringComparer.Ordinal)
                    .Where(group => group.Skip(1).Any())
                    .Select(group => group.Key)
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var duplicateRequestTypes = requestTypes
            .GroupBy(entry => entry.Value.Item2)
            .Where(group => group.Skip(1).Any())
            .Select(group => group.Key)
            .Concat(
                effectiveDescriptors
                    .Where(entry => entry.Value.RequestType != null)
                    .GroupBy(entry => entry.Value.RequestType!)
                    .Where(group => group.Skip(1).Any())
                    .Select(group => group.Key)
            )
            .Distinct()
            .OrderBy(TypeDisplayName, StringComparer.Ordinal)
            .ToArray();

        var duplicateJobTypes = functions
            .Where(entry => entry.Value.JobType != null)
            .GroupBy(entry => entry.Value.JobType!)
            .Where(group => group.Skip(1).Any())
            .Select(group => group.Key)
            .OrderBy(TypeDisplayName, StringComparer.Ordinal)
            .ToArray();

        var reservedNames = functions
            .Select(entry => entry.Key)
            .Concat(descriptors.Select(entry => entry.Key))
            .Where(JobContract.IsReservedWorkflowFunction)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (reservedNames.Length > 0)
        {
            throw new InvalidOperationException(
                $"Job function name '{reservedNames[0]}' is reserved for internal workflow execution."
            );
        }

        if (duplicateFunctionNames.Length > 0 || duplicateRequestTypes.Length > 0 || duplicateJobTypes.Length > 0)
        {
            var conflicts = duplicateFunctionNames
                .Select(name => $"Function name '{name}' is registered more than once.")
                .Concat(
                    duplicateRequestTypes.Select(type =>
                        $"Request type '{TypeDisplayName(type)}' is mapped more than once."
                    )
                )
                .Concat(
                    duplicateJobTypes.Select(type => $"Job type '{TypeDisplayName(type)}' is mapped more than once.")
                );
            throw new InvalidOperationException(
                $"Job function registration conflicts were found:{Environment.NewLine}{string.Join(Environment.NewLine, conflicts)}"
            );
        }

        // Cron configuration tokens resolve against this host's configuration, so every consumer of the frozen
        // registry sees the effective expression.
        var frozenFunctions = functions
            .ToDictionary(
                entry => entry.Key,
                entry =>
                    configuration is null || !_IsConfigurationToken(entry.Value.CronExpression)
                        ? entry.Value
                        : entry.Value with
                        {
                            CronExpression = _ResolveCronExpression(entry.Value.CronExpression, configuration),
                        },
                StringComparer.Ordinal
            )
            .ToFrozenDictionary(StringComparer.Ordinal);
        var frozenRequestTypes = requestTypes
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            .ToFrozenDictionary(StringComparer.Ordinal);
        var frozenDescriptors = effectiveDescriptors
            .ToDictionary(
                entry => entry.Key,
                entry => _ResolveCronExpression(entry.Value, configuration),
                StringComparer.Ordinal
            )
            .ToFrozenDictionary(StringComparer.Ordinal);

        return new JobFunctionRegistry(
            frozenFunctions,
            frozenRequestTypes,
            frozenDescriptors,
            IndexDescriptorsByRequestType(frozenDescriptors),
            IndexDescriptorsByJobType(frozenFunctions, frozenDescriptors)
        );
    }

    internal static FrozenDictionary<Type, JobFunctionDescriptor> IndexDescriptorsByRequestType(
        IReadOnlyDictionary<string, JobFunctionDescriptor> descriptors
    ) =>
        descriptors
            .Values.Where(descriptor => descriptor.RequestType != null)
            .ToFrozenDictionary(descriptor => descriptor.RequestType!, descriptor => descriptor);

    internal static FrozenDictionary<Type, JobFunctionDescriptor> IndexDescriptorsByJobType(
        IReadOnlyDictionary<string, JobFunctionRegistration> functions,
        IReadOnlyDictionary<string, JobFunctionDescriptor> descriptors
    ) =>
        functions
            .Where(entry => entry.Value.JobType != null && descriptors.ContainsKey(entry.Key))
            .ToFrozenDictionary(entry => entry.Value.JobType!, entry => descriptors[entry.Key]);

    private static JobFunctionDescriptor _ResolveCronExpression(
        JobFunctionDescriptor descriptor,
        IConfiguration? configuration
    )
    {
        var cronExpression =
            configuration == null
                ? descriptor.CronExpression
                : _ResolveCronExpression(descriptor.CronExpression, configuration);

        return string.Equals(cronExpression, descriptor.CronExpression, StringComparison.Ordinal)
            ? descriptor
            : descriptor.With(cronExpression: cronExpression);
    }

    /// <summary>
    /// Resolves a <c>%name%</c> cron expression from <paramref name="configuration"/> the way a <c>[Job(Cron)]</c>
    /// value resolves; any other expression, or a key with no configured value, is returned unchanged.
    /// </summary>
    internal static string ResolveCronExpression(string cronExpression, IConfiguration? configuration)
    {
        return configuration is null ? cronExpression : _ResolveCronExpression(cronExpression, configuration);
    }

    private static string _ResolveCronExpression(string cronExpression, IConfiguration configuration)
    {
        if (!_IsConfigurationToken(cronExpression))
        {
            return cronExpression;
        }

        var mappedCronExpression = configuration[cronExpression.Trim('%')];
        return string.IsNullOrEmpty(mappedCronExpression) ? cronExpression : mappedCronExpression;
    }

    private static bool _IsConfigurationToken(string cronExpression)
    {
        return cronExpression.StartsWith('%', StringComparison.Ordinal);
    }

    /// <summary>How a registration conflict names a type.</summary>
    internal static string TypeDisplayName(Type type)
    {
        return type.FullName ?? type.Name;
    }
}

/// <summary>
/// One host's immutable job registry. Everything that dispatches, schedules, or displays jobs reads this instance, never
/// process-wide state, so two hosts in one process can register different modules, tuning, and filters.
/// </summary>
internal sealed record JobFunctionRegistry(
    FrozenDictionary<string, JobFunctionRegistration> Functions,
    FrozenDictionary<string, (string, Type)> RequestTypes,
    FrozenDictionary<string, JobFunctionDescriptor> Descriptors,
    FrozenDictionary<Type, JobFunctionDescriptor> DescriptorsByRequestType,
    FrozenDictionary<Type, JobFunctionDescriptor> DescriptorsByJobType
)
{
    /// <summary>The host's ordered schedule and execute middleware.</summary>
    public JobMiddlewarePipeline Middleware { get; init; } = JobMiddlewarePipeline.Empty;

    /// <summary>
    /// Which registered jobs this host claims and executes. Every registered job stays schedulable regardless.
    /// </summary>
    public JobsRunFilter RunFilter { get; init; } = JobsRunFilter.All;

    /// <summary>The cluster-wide concurrency limit of every job that declares or is tuned to one.</summary>
    public JobsClusterConcurrency ClusterConcurrency { get; init; } = JobsClusterConcurrency.None;

    /// <summary>Node-death overrides tuned per job identity.</summary>
    public FrozenDictionary<string, JobOptions> OptionsByFunction { get; init; } = [];

    /// <summary>
    /// The resolved failure policy of every registered job: the tuned policy, else the declared one, else
    /// <see cref="DefaultFailurePolicy"/>, with <c>Headless:Jobs:Jobs:{identity}:FailurePolicy</c> configuration
    /// applied last.
    /// </summary>
    public FrozenDictionary<string, FailurePolicyDefinition> FailurePolicies
    {
        get;
        init
        {
            field = value;
            // Policies are frozen per host, so each is flattened once here instead of on every scheduling call.
            _flattenedFailurePolicies = value.ToFrozenDictionary(
                pair => pair.Key,
                pair => JobSchedulingPolicies.Flatten(pair.Value),
                value.Comparer
            );
        }
    } = [];

    /// <summary>
    /// The host's default failure policy, or no retries when the host sets none. Every registered job has its own entry
    /// in <see cref="FailurePolicies"/>, so only a function this host does not register reads it.
    /// </summary>
    public FailurePolicyDefinition DefaultFailurePolicy
    {
        get;
        init
        {
            field = value;
            _flattenedDefaultFailurePolicy = JobSchedulingPolicies.Flatten(value);
        }
    } = FailurePolicyDefinition.None;

    /// <summary>
    /// Resolved per-attempt execution timeout of every registered job: configuration, else tuning, else attribute
    /// declaration, else <see cref="DefaultExecutionTimeout"/>. <see langword="null"/> means no timeout.
    /// </summary>
    public FrozenDictionary<string, TimeSpan?> ExecutionTimeouts { get; init; } = [];

    /// <summary>The host's default execution timeout; <see langword="null"/> means no timeout by default.</summary>
    public TimeSpan? DefaultExecutionTimeout { get; init; }

    /// <summary>
    /// Returns the effective per-attempt execution timeout for <paramref name="functionName"/>, or
    /// <see langword="null"/> when the job runs without an execution timeout.
    /// </summary>
    public TimeSpan? GetExecutionTimeout(string functionName)
    {
        if (ExecutionTimeouts.TryGetValue(functionName, out var resolved))
        {
            return resolved;
        }

        // Direct JobFunctionRegistryBuilder.Build callers (unit tests) populate Functions without JobsCatalogBuilder.
        if (Functions.TryGetValue(functionName, out var registration) && registration.ExecutionTimeout is { } declared)
        {
            return declared > TimeSpan.Zero ? declared : null;
        }

        return DefaultExecutionTimeout;
    }

    private FrozenDictionary<string, (int Retries, TimeSpan[]? RetryDelays)> _flattenedFailurePolicies = [];

    private (int Retries, TimeSpan[]? RetryDelays) _flattenedDefaultFailurePolicy = JobSchedulingPolicies.Flatten(
        FailurePolicyDefinition.None
    );

    /// <summary>
    /// Returns the failure policy that classifies and paces the retries of <paramref name="functionName"/>. A function
    /// this host does not register, such as a row another deployment scheduled, takes the host default.
    /// </summary>
    public FailurePolicyDefinition GetFailurePolicy(string functionName) =>
        FailurePolicies.GetValueOrDefault(functionName) ?? DefaultFailurePolicy;

    /// <summary>
    /// Returns <see cref="GetFailurePolicy"/> of <paramref name="functionName"/> flattened by
    /// <see cref="JobSchedulingPolicies.Flatten"/>. The delays are a fresh array on every call, because callers
    /// store them on a job row they may still change.
    /// </summary>
    public (int Retries, TimeSpan[]? RetryDelays) GetFlattenedFailurePolicy(string functionName)
    {
        var (retries, retryDelays) = _flattenedFailurePolicies.TryGetValue(functionName, out var flattened)
            ? flattened
            : _flattenedDefaultFailurePolicy;

        return (retries, retryDelays?.ToArray());
    }
}

/// <summary>
/// Helper for deserializing a typed argument payload for a job run.
/// </summary>
public static class JobsRequestProvider
{
    /// <summary>
    /// Reads and deserializes the typed request payload stored for the current job execution. Returns
    /// <see langword="default"/> only when no payload is stored for the job.
    /// </summary>
    /// <typeparam name="T">The expected request type.</typeparam>
    /// <param name="context">The current job execution context.</param>
    /// <param name="cancellationToken">Token that can abort the persistence read.</param>
    /// <returns>The deserialized request, or <see langword="default"/> when the job stored no request.</returns>
    /// <remarks>
    /// A failure to read the row fails the attempt, and the retry pipeline classifies it like any other job failure. A
    /// stored request that cannot be deserialized ends the run at once, because every attempt would read the same
    /// bytes. Neither is ever converted into a handler invocation with a default payload: doing so would either surface
    /// the infrastructure fault as a misleading <see cref="NullReferenceException"/> from consumer code or record a job
    /// as succeeded although its payload was never processed.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    public static async Task<T?> GetRequestAsync<T>(JobContext context, CancellationToken cancellationToken)
    {
        var internalJobsManager = context.ServiceScope.ServiceProvider.GetRequiredService<IInternalJobManager>();

        try
        {
            return await internalJobsManager.GetRequestAsync<T>(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Observability only — the failure is rethrown. This records the request type, which the generic job
            // failure record does not carry. Resolved with GetService so a missing instrumentation registration
            // cannot replace the real payload failure with a DI exception.
            context
                .ServiceScope.ServiceProvider.GetService<IJobsInstrumentation>()
                ?.LogRequestDeserializationFailure(
                    typeof(T).FullName!,
                    context.FunctionName,
                    context.Id,
                    context.Type,
                    e
                );

            throw;
        }
    }
}
