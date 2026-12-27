// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Globalization;
using Headless.Checks;
using Headless.Reliability;
using Microsoft.Extensions.Configuration;

namespace Headless.Jobs;

/// <summary>
/// Collects one host's generated job registrations while its job registry is built. Each generated
/// <see cref="IJobsModule"/> writes its functions, argument types, descriptors, and middleware here.
/// </summary>
/// <remarks>
/// A builder exists only while one host's registry is being built and is discarded when that registry freezes, so
/// generated registrations never reach process-wide state. Every entry remembers the module that added it, which lets a
/// cross-module conflict name both modules.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class JobsCatalogBuilder
{
    /// <summary>The configuration section whose children tune jobs by identity.</summary>
    internal const string TuningConfigurationSection = "Headless:Jobs:Jobs";

    /// <summary>The source of every entry the framework registers itself rather than through a generated module.</summary>
    internal const string FrameworkSource = "Headless.Jobs";

    private readonly List<(string Source, string Name, JobFunctionRegistration Registration)> _functions = [];
    private readonly List<(string Source, string Name, (string, Type) RequestType)> _requestTypes = [];
    private readonly List<(string Source, string Name, JobFunctionDescriptor Descriptor)> _descriptors = [];
    private readonly List<JobScheduleMiddlewareRegistration> _schedule = [];
    private readonly List<JobExecuteMiddlewareRegistration> _execute = [];
    private string _source = FrameworkSource;

    internal JobsCatalogBuilder() { }

    /// <summary>Adds generated job registrations, keyed by job identity.</summary>
    /// <param name="functions">The registrations to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="functions"/> is <see langword="null"/>.</exception>
    public void AddFunctions(IDictionary<string, JobFunctionRegistration> functions)
    {
        Argument.IsNotNull(functions);
        _functions.AddRange(functions.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds generated argument types, keyed by job identity.</summary>
    /// <param name="requestTypes">The argument type names and types to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="requestTypes"/> is <see langword="null"/>.</exception>
    public void AddRequestTypes(IDictionary<string, (string, Type)> requestTypes)
    {
        Argument.IsNotNull(requestTypes);
        _requestTypes.AddRange(requestTypes.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds generated descriptors, keyed by job identity.</summary>
    /// <param name="descriptors">The descriptors to add.</param>
    /// <exception cref="ArgumentNullException"><paramref name="descriptors"/> is <see langword="null"/>.</exception>
    public void AddDescriptors(IDictionary<string, JobFunctionDescriptor> descriptors)
    {
        Argument.IsNotNull(descriptors);
        _descriptors.AddRange(descriptors.Select(entry => (_source, entry.Key, entry.Value)));
    }

    /// <summary>Adds one generated schedule middleware declaration.</summary>
    /// <param name="identity">The stable middleware identity that breaks priority ties.</param>
    /// <param name="function">The job identity the middleware is limited to, or <see langword="null"/> for every job.</param>
    /// <param name="priority">Ordering priority; lower values run first.</param>
    /// <param name="dispatch">Resolves and invokes the middleware.</param>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> or <paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddScheduleMiddleware(
        string identity,
        string? function,
        int priority,
        JobScheduleMiddlewareDispatch dispatch
    )
    {
        Argument.IsNotNull(identity);
        Argument.IsNotNull(dispatch);
        _schedule.Add(new(identity, function, priority, dispatch));
    }

    /// <summary>Adds one generated execute middleware declaration.</summary>
    /// <param name="identity">The stable middleware identity that breaks priority ties.</param>
    /// <param name="function">The job identity the middleware is limited to, or <see langword="null"/> for every job.</param>
    /// <param name="priority">Ordering priority; lower values run first.</param>
    /// <param name="dispatch">Resolves and invokes the middleware.</param>
    /// <exception cref="ArgumentNullException"><paramref name="identity"/> or <paramref name="dispatch"/> is <see langword="null"/>.</exception>
    public void AddExecuteMiddleware(
        string identity,
        string? function,
        int priority,
        JobExecuteMiddlewareDispatch dispatch
    )
    {
        Argument.IsNotNull(identity);
        Argument.IsNotNull(dispatch);
        _execute.Add(new(identity, function, priority, dispatch));
    }

    /// <summary>Runs one module's generated registration, attributing its entries to the module.</summary>
    internal void AddModule(Type moduleType, Action<JobsCatalogBuilder> register)
    {
        _source = moduleType.FullName ?? moduleType.Name;
        try
        {
            register(this);
        }
        finally
        {
            _source = FrameworkSource;
        }
    }

    /// <summary>
    /// Freezes the catalog into one host's registry: detects conflicts across modules, applies tuning and then
    /// configuration, resolves every job's failure policy, and resolves the host's run filter.
    /// </summary>
    /// <param name="tunings">The host's <c>Tune</c> calls, in registration order.</param>
    /// <param name="runOnly">The host's <c>RunOnly</c> entries.</param>
    /// <param name="configuration">The configuration whose <c>Headless:Jobs:Jobs</c> section tunes jobs, if any.</param>
    /// <param name="defaultFailurePolicy">
    /// The failure policy of a job that neither declares nor tunes one, or <see langword="null"/> when the host sets no
    /// default, which makes every such job an error.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// Two modules declare one identity, argument type, or job type; tuning or configuration names an unknown job or
    /// carries an invalid value; a declared failure policy is null or invalid; a job has no failure policy from its
    /// declaration, its tuning, or the host default; or a <c>RunOnly</c> entry matches no
    /// registered job.
    /// </exception>
    internal JobFunctionRegistry Build(
        IEnumerable<JobTuning> tunings,
        IReadOnlyCollection<string> runOnly,
        IConfiguration? configuration,
        FailurePolicyDefinition? defaultFailurePolicy = null,
        TimeSpan? defaultExecutionTimeout = null
    )
    {
        _ThrowOnConflicts();

        var registry = JobFunctionRegistryBuilder.Build(
            [.. _functions.Select(x => new KeyValuePair<string, JobFunctionRegistration>(x.Name, x.Registration))],
            [.. _requestTypes.Select(x => new KeyValuePair<string, (string, Type)>(x.Name, x.RequestType))],
            [.. _descriptors.Select(x => new KeyValuePair<string, JobFunctionDescriptor>(x.Name, x.Descriptor))],
            configuration
        );

        var functions = registry.Functions.ToDictionary(StringComparer.Ordinal);
        var descriptors = registry.Descriptors.ToDictionary(StringComparer.Ordinal);
        var options = new Dictionary<string, JobOptions>(StringComparer.Ordinal);
        var schedule = new List<JobScheduleMiddlewareRegistration>(_schedule);
        var execute = new List<JobExecuteMiddlewareRegistration>(_execute);
        var tunedPolicies = new Dictionary<string, FailurePolicyDefinition>(StringComparer.Ordinal);
        var policyOverrides = new List<ConfiguredFailurePolicy>();
        var tunedTimeouts = new Dictionary<string, JobExecutionTimeoutOverride>(StringComparer.Ordinal);
        var configuredTimeouts = new Dictionary<string, JobExecutionTimeoutOverride>(StringComparer.Ordinal);
        var errors = new List<string>();

        if (
            defaultExecutionTimeout is { } defaultTimeout
            && (
                defaultTimeout <= TimeSpan.Zero
                || defaultTimeout == Timeout.InfiniteTimeSpan
                || defaultTimeout > JobContract.MaxExecutionTimeout
            )
        )
        {
            errors.Add(
                $"Default execution timeout '{defaultTimeout}' must be greater than zero and at most {JobContract.MaxExecutionTimeout}."
            );
        }

        foreach (var tuning in tunings)
        {
            if (!functions.ContainsKey(tuning.Identity))
            {
                errors.Add($"Tune names job '{tuning.Identity}', which no registered module declares.");
                continue;
            }

            _Apply(
                functions,
                descriptors,
                tuning.Identity,
                tuning.MaxConcurrency,
                tuning.ClusterMaxConcurrency,
                tuning.Priority
            );
            if (tuning.Options is { } tunedOptions)
            {
                options[tuning.Identity] = tunedOptions;
            }

            if (tuning.FailurePolicy is { } tunedPolicy)
            {
                tunedPolicies[tuning.Identity] = tunedPolicy;
            }

            if (tuning.ExecutionTimeout.HasValue)
            {
                tunedTimeouts[tuning.Identity] = tuning.ExecutionTimeout;
            }

            _AddMissingMiddleware(schedule, tuning.ScheduleMiddleware);
            _AddMissingMiddleware(execute, tuning.ExecuteMiddleware);
        }

        if (configuration is not null)
        {
            _ApplyConfiguration(configuration, functions, descriptors, policyOverrides, configuredTimeouts, errors);
        }

        var failurePolicies = _ResolveFailurePolicies(
            functions,
            tunedPolicies,
            policyOverrides,
            defaultFailurePolicy,
            errors
        );
        var executionTimeouts = _ResolveExecutionTimeouts(
            functions,
            tunedTimeouts,
            configuredTimeouts,
            defaultExecutionTimeout,
            errors
        );

        if (errors.Count != 0)
        {
            throw new InvalidOperationException(
                $"Jobs tuning is invalid:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}"
            );
        }

        foreach (var (identity, resolvedTimeout) in executionTimeouts)
        {
            functions[identity] = functions[identity] with { ExecutionTimeout = resolvedTimeout };
        }

        var frozenFunctions = functions.ToFrozenDictionary(StringComparer.Ordinal);
        var frozenDescriptors = descriptors.ToFrozenDictionary(StringComparer.Ordinal);

        return registry with
        {
            Functions = frozenFunctions,
            Descriptors = frozenDescriptors,
            DescriptorsByRequestType = JobFunctionRegistryBuilder.IndexDescriptorsByRequestType(frozenDescriptors),
            DescriptorsByJobType = JobFunctionRegistryBuilder.IndexDescriptorsByJobType(
                frozenFunctions,
                frozenDescriptors
            ),
            Middleware = JobMiddlewarePipeline.Create(schedule, execute),
            // Resolved against every registered identity, so a filter never makes a job unschedulable.
            RunFilter = JobsRunFilter.Create(runOnly, frozenFunctions.Keys),
            ClusterConcurrency = JobsClusterConcurrency.Create(frozenFunctions),
            OptionsByFunction = options.ToFrozenDictionary(StringComparer.Ordinal),
            FailurePolicies = failurePolicies.ToFrozenDictionary(StringComparer.Ordinal),
            DefaultFailurePolicy = defaultFailurePolicy ?? FailurePolicyDefinition.None,
            ExecutionTimeouts = executionTimeouts.ToFrozenDictionary(StringComparer.Ordinal),
            DefaultExecutionTimeout = defaultExecutionTimeout,
        };
    }

    /// <summary>
    /// Resolves one effective execution timeout per job: configuration, else tuning, else the declared attribute value
    /// (<see cref="TimeSpan.Zero"/> explicitly turns off the host default), else the host default. Every declared
    /// timeout is validated even when overridden so a broken declaration fails startup on every host.
    /// </summary>
    private Dictionary<string, TimeSpan?> _ResolveExecutionTimeouts(
        Dictionary<string, JobFunctionRegistration> functions,
        Dictionary<string, JobExecutionTimeoutOverride> tunedTimeouts,
        Dictionary<string, JobExecutionTimeoutOverride> configuredTimeouts,
        TimeSpan? defaultExecutionTimeout,
        List<string> errors
    )
    {
        var resolved = new Dictionary<string, TimeSpan?>(functions.Count, StringComparer.Ordinal);
        foreach (var (identity, registration) in functions)
        {
            var declared = _ReadDeclaredExecutionTimeout(identity, registration, errors);

            var effective =
                configuredTimeouts.TryGetValue(identity, out var configured) ? configured.Timeout
                : tunedTimeouts.TryGetValue(identity, out var tuned) ? tuned.Timeout
                : declared.HasValue ? declared.Timeout
                : defaultExecutionTimeout;

            resolved[identity] = effective;
        }

        return resolved;
    }

    private JobExecutionTimeoutOverride _ReadDeclaredExecutionTimeout(
        string identity,
        JobFunctionRegistration registration,
        List<string> errors
    )
    {
        if (registration.ExecutionTimeout is not { } declared)
        {
            return default;
        }

        if (declared == TimeSpan.Zero)
        {
            return new(HasValue: true, Timeout: null);
        }

        if (
            declared < TimeSpan.Zero
            || declared == Timeout.InfiniteTimeSpan
            || declared > JobContract.MaxExecutionTimeout
        )
        {
            errors.Add(
                $"Execution timeout '{declared}' of job '{identity}' in '{_SourceOf(identity)}' must be TimeSpan.Zero (disabled) or greater than zero and at most {JobContract.MaxExecutionTimeout}."
            );
            return default;
        }

        return new(HasValue: true, declared);
    }

    /// <summary>
    /// Resolves one failure policy per job: the tuned policy, else the declared one, else the host default, then the
    /// configured numeric overrides. The declared factory runs for every job, even a tuned one, so a broken declaration
    /// fails startup on every host instead of only on hosts that do not tune it. A job with none of the three is an
    /// error even when configuration sets its numbers: configuration adjusts a policy and cannot state one.
    /// </summary>
    private Dictionary<string, FailurePolicyDefinition> _ResolveFailurePolicies(
        Dictionary<string, JobFunctionRegistration> functions,
        Dictionary<string, FailurePolicyDefinition> tunedPolicies,
        List<ConfiguredFailurePolicy> policyOverrides,
        FailurePolicyDefinition? defaultFailurePolicy,
        List<string> errors
    )
    {
        var resolved = new Dictionary<string, FailurePolicyDefinition>(StringComparer.Ordinal);
        List<string>? undecided = null;
        foreach (var (identity, registration) in functions)
        {
            var declared = _BuildDeclaredFailurePolicy(identity, registration, errors);
            var policy = tunedPolicies.GetValueOrDefault(identity) ?? declared ?? defaultFailurePolicy;

            if (policy is not null)
            {
                resolved[identity] = policy;
            }
            else if (registration.FailurePolicy is null)
            {
                // A declared policy that did not build has its own error already.
                (undecided ??= []).Add(identity);
            }
        }

        if (undecided is not null)
        {
            undecided.Sort(StringComparer.Ordinal);
            var jobs = string.Join(", ", undecided.Select(identity => $"'{identity}' in '{_SourceOf(identity)}'"));
            errors.Add(
                $"These jobs have no failure policy: {jobs}. State one with [Job(..., FailurePolicy = typeof(TPolicy))] "
                    + "on the job, with Tune(identity, job => job.FailurePolicy<TPolicy>()) on the host, or for every "
                    + "such job with options.DefaultFailurePolicy<TPolicy>() in AddHeadlessJobs. For a job that must "
                    + $"not retry, TPolicy is {nameof(NoRetryFailurePolicy)}. {TuningConfigurationSection} "
                    + "configuration only adjusts a policy."
            );
        }

        foreach (var (identity, path, overrides) in policyOverrides)
        {
            // Whether the numbers are valid depends on the policy they adjust, and a job without one has its error above.
            if (!resolved.TryGetValue(identity, out var policy))
            {
                continue;
            }

            try
            {
                resolved[identity] = policy.With(overrides);
            }
            catch (ArgumentException exception)
            {
                errors.Add($"Configuration '{path}' does not describe a valid failure policy: {exception.Message}");
            }
        }

        return resolved;
    }

    private FailurePolicyDefinition? _BuildDeclaredFailurePolicy(
        string identity,
        JobFunctionRegistration registration,
        List<string> errors
    )
    {
        if (registration.FailurePolicy is not { } factory)
        {
            return null;
        }

        var policy = factory();
        if (policy is null)
        {
            errors.Add($"The failure policy factory of job '{identity}' in '{_SourceOf(identity)}' returned null.");
            return null;
        }

        try
        {
            return policy.Build();
        }
        catch (ArgumentException exception)
        {
            var type = policy.GetType();
            errors.Add(
                $"Failure policy {type.FullName ?? type.Name} of job '{identity}' in '{_SourceOf(identity)}' is invalid: {exception.Message}"
            );
            return null;
        }
    }

    // Looked up only to word an error, so the scan stays off the per-job path that succeeds.
    private string _SourceOf(string identity) =>
        _functions.First(x => string.Equals(x.Name, identity, StringComparison.Ordinal)).Source;

    private static void _ApplyConfiguration(
        IConfiguration configuration,
        Dictionary<string, JobFunctionRegistration> functions,
        Dictionary<string, JobFunctionDescriptor> descriptors,
        List<ConfiguredFailurePolicy> policyOverrides,
        Dictionary<string, JobExecutionTimeoutOverride> configuredTimeouts,
        List<string> errors
    )
    {
        foreach (var job in configuration.GetSection(TuningConfigurationSection).GetChildren())
        {
            var path = $"{TuningConfigurationSection}:{job.Key}";
            if (!functions.ContainsKey(job.Key))
            {
                errors.Add($"Configuration '{path}' names job '{job.Key}', which no registered module declares.");
                continue;
            }

            int? maxConcurrency = null;
            int? clusterMaxConcurrency = null;
            JobPriority? priority = null;
            foreach (var setting in job.GetChildren())
            {
                if (string.Equals(setting.Key, "Concurrency", StringComparison.OrdinalIgnoreCase))
                {
                    maxConcurrency = _ReadConcurrency(setting, errors) ?? maxConcurrency;
                }
                else if (string.Equals(setting.Key, "ClusterConcurrency", StringComparison.OrdinalIgnoreCase))
                {
                    clusterMaxConcurrency = _ReadConcurrency(setting, errors) ?? clusterMaxConcurrency;
                }
                else if (string.Equals(setting.Key, "Priority", StringComparison.OrdinalIgnoreCase))
                {
                    if (
                        Enum.TryParse<JobPriority>(setting.Value, ignoreCase: true, out var value)
                        && Enum.IsDefined(value)
                        && !int.TryParse(setting.Value, CultureInfo.InvariantCulture, out _)
                    )
                    {
                        priority = value;
                    }
                    else
                    {
                        errors.Add(
                            $"Configuration '{setting.Path}' must name a job priority: {string.Join(", ", Enum.GetNames<JobPriority>())}."
                        );
                    }
                }
                else if (string.Equals(setting.Key, "FailurePolicy", StringComparison.OrdinalIgnoreCase))
                {
                    if (_ReadFailurePolicy(setting, errors) is { } overrides)
                    {
                        policyOverrides.Add(new(job.Key, setting.Path, overrides));
                    }
                }
                else if (string.Equals(setting.Key, "Timeout", StringComparison.OrdinalIgnoreCase))
                {
                    if (_ReadTimeout(setting, errors) is { HasValue: true } timeoutOverride)
                    {
                        configuredTimeouts[job.Key] = timeoutOverride;
                    }
                }
                else
                {
                    errors.Add(
                        $"Configuration '{setting.Path}' is not a job setting. Supported settings are Concurrency, ClusterConcurrency, Priority, Timeout, and FailurePolicy."
                    );
                }
            }

            _Apply(functions, descriptors, job.Key, maxConcurrency, clusterMaxConcurrency, priority);
        }
    }

    private static JobExecutionTimeoutOverride _ReadTimeout(IConfigurationSection setting, List<string> errors)
    {
        if (string.Equals(setting.Value, "None", StringComparison.OrdinalIgnoreCase))
        {
            return new(HasValue: true, Timeout: null);
        }

        if (
            setting.Value is not null
            && setting.Value.Contains(':', StringComparison.Ordinal)
            && TimeSpan.TryParse(setting.Value, CultureInfo.InvariantCulture, out var timeout)
            && timeout > TimeSpan.Zero
            && timeout != Timeout.InfiniteTimeSpan
            && timeout <= JobContract.MaxExecutionTimeout
        )
        {
            return new(HasValue: true, timeout);
        }

        errors.Add(
            $"Configuration '{setting.Path}' must be a positive TimeSpan containing ':' such as '00:00:30' (up to {JobContract.MaxExecutionTimeout}; bare numbers are not accepted), or 'None' to disable the timeout."
        );
        return default;
    }

    private static int? _ReadConcurrency(IConfigurationSection setting, List<string> errors)
    {
        if (
            int.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= 0
        )
        {
            return value;
        }

        errors.Add($"Configuration '{setting.Path}' must be a non-negative integer.");
        return null;
    }

    // Only the numbers are configurable: fail rules are code, so they always come from the resolved policy.
    private static FailurePolicyOverrides? _ReadFailurePolicy(IConfigurationSection section, List<string> errors)
    {
        var settings = section.GetChildren().Select(setting => (setting.Key, setting.Path, setting.Value));

        return FailurePolicyOverrides.TryParse(settings, errors, out var overrides) ? overrides : null;
    }

    private static void _Apply(
        Dictionary<string, JobFunctionRegistration> functions,
        Dictionary<string, JobFunctionDescriptor> descriptors,
        string identity,
        int? maxConcurrency,
        int? clusterMaxConcurrency,
        JobPriority? priority
    )
    {
        if (maxConcurrency is null && clusterMaxConcurrency is null && priority is null)
        {
            return;
        }

        var registration = functions[identity];
        functions[identity] = registration with
        {
            MaxConcurrency = maxConcurrency ?? registration.MaxConcurrency,
            ClusterMaxConcurrency = clusterMaxConcurrency ?? registration.ClusterMaxConcurrency,
            Priority = priority ?? registration.Priority,
        };

        if (descriptors.TryGetValue(identity, out var descriptor))
        {
            descriptors[identity] = descriptor.With(priority: priority, maxConcurrency: maxConcurrency);
        }
    }

    private void _ThrowOnConflicts()
    {
        var conflicts = new List<string>();

        // A module lists each identity once, so an identity seen from two sources is a cross-module conflict. The same
        // identity added twice by one source is a hand-written registration error and still fails in the registry build.
        conflicts.AddRange(
            _functions
                .Select(x => (x.Source, Key: x.Name))
                .Concat(_descriptors.Select(x => (x.Source, Key: x.Name)))
                .GroupBy(x => x.Key, StringComparer.Ordinal)
                .Select(group => (group.Key, Sources: _Sources(group.Select(x => x.Source))))
                .Where(x => x.Sources.Length > 1)
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => $"Job '{x.Key}' is declared by {_JoinSources(x.Sources)}.")
        );

        conflicts.AddRange(
            _descriptors
                .Where(x => x.Descriptor.RequestType is not null)
                .Select(x => (x.Source, x.Name, Type: x.Descriptor.RequestType!))
                .Concat(_requestTypes.Select(x => (x.Source, x.Name, Type: x.RequestType.Item2)))
                .GroupBy(x => x.Type)
                .Select(group =>
                    (
                        Type: group.Key,
                        Sources: _Sources(group.Select(x => x.Source)),
                        Jobs: group.Select(x => x.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    )
                )
                .Where(x => x.Sources.Length > 1)
                .OrderBy(x => JobFunctionRegistryBuilder.TypeDisplayName(x.Type), StringComparer.Ordinal)
                .Select(x =>
                    $"Argument type '{JobFunctionRegistryBuilder.TypeDisplayName(x.Type)}' is taken by jobs {string.Join(", ", x.Jobs.Select(job => $"'{job}'"))} in {_JoinSources(x.Sources)}."
                )
        );

        conflicts.AddRange(
            _functions
                .Where(x => x.Registration.JobType is not null)
                .GroupBy(x => x.Registration.JobType!)
                .Select(group => (Type: group.Key, Sources: _Sources(group.Select(x => x.Source))))
                .Where(x => x.Sources.Length > 1)
                .OrderBy(x => JobFunctionRegistryBuilder.TypeDisplayName(x.Type), StringComparer.Ordinal)
                .Select(x =>
                    $"Job type '{JobFunctionRegistryBuilder.TypeDisplayName(x.Type)}' is registered by {_JoinSources(x.Sources)}."
                )
        );

        if (conflicts.Count != 0)
        {
            throw new InvalidOperationException(
                $"Jobs modules conflict:{Environment.NewLine}{string.Join(Environment.NewLine, conflicts)}"
            );
        }
    }

    private static string[] _Sources(IEnumerable<string> sources) =>
        [.. sources.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string _JoinSources(string[] sources) => string.Join(" and ", sources.Select(x => $"'{x}'"));

    /// <summary>
    /// Appends each tuned middleware the list does not already hold for the same identity and job, in tuning order, so
    /// the same middleware tuned twice onto one job still runs once.
    /// </summary>
    private static void _AddMissingMiddleware<T>(List<T> registered, IEnumerable<T> tuned)
        where T : IJobMiddlewareRegistration
    {
        foreach (var middleware in tuned)
        {
            var exists = registered.Exists(existing =>
                string.Equals(existing.Identity, middleware.Identity, StringComparison.Ordinal)
                && string.Equals(existing.Function, middleware.Function, StringComparison.Ordinal)
            );
            if (!exists)
            {
                registered.Add(middleware);
            }
        }
    }
}

/// <summary>One job's <c>FailurePolicy</c> configuration section, applied after its policy is otherwise resolved.</summary>
internal readonly record struct ConfiguredFailurePolicy(string Identity, string Path, FailurePolicyOverrides Overrides);
