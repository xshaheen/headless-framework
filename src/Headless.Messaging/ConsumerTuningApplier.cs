// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Reliability;
using Microsoft.Extensions.Configuration;

namespace Headless.Messaging;

/// <summary>Applies <c>Tune</c> calls and then configuration to the host's consumers, by identity.</summary>
internal static class ConsumerTuningApplier
{
    /// <summary>The configuration section whose children tune consumers by identity.</summary>
    internal const string TuningConfigurationSection = "Headless:Messaging:Consumers";

    /// <summary>
    /// Returns <paramref name="consumers"/> with every tuning applied, in the same order. A consumer that covers several
    /// messages has one entry per message, and each takes the tuning of its identity.
    /// </summary>
    /// <param name="consumers">The host's consumers, one entry per consumed message.</param>
    /// <param name="controls">The tunings and configuration to apply.</param>
    /// <param name="errors">Collects a tuning that names an unknown identity or carries an invalid value.</param>
    public static ConsumerMetadata[] Apply(
        IReadOnlyList<ConsumerMetadata> consumers,
        MessagingHostControls controls,
        List<string> errors
    )
    {
        var tuned = consumers.ToArray();
        var identities = consumers.Select(static x => x.ConsumerIdentity).ToHashSet(StringComparer.Ordinal);

        foreach (var tuning in controls.Tunings)
        {
            if (!identities.Contains(tuning.Identity))
            {
                errors.Add($"Tune names consumer '{tuning.Identity}', which no registered consumer declares.");
                continue;
            }

            if (
                _RejectDurableSettingsOnEveryInstance(tuned, tuning.Identity, "Tune", tuning, errors)
                || _RejectBatchSettingsOnSingleMessageConsumer(tuned, tuning.Identity, "Tune", tuning, errors)
            )
            {
                continue;
            }

            _Apply(tuned, tuning.Identity, metadata => _Tune(metadata, tuning));
        }

        // The host default fills in only after every Tune call, so a tuned policy replaces the declared one and an
        // undeclared, untuned consumer still gets a policy that configuration can then adjust.
        for (var index = 0; index < tuned.Length; index++)
        {
            if (tuned[index] is { EveryInstance: false, FailurePolicy: null })
            {
                tuned[index] = tuned[index] with { FailurePolicy = controls.DefaultFailurePolicy };
            }
        }

        if (controls.Configuration is { } configuration)
        {
            _ApplyConfiguration(configuration, tuned, identities, errors);
        }

        return tuned;
    }

    private static ConsumerMetadata _Tune(ConsumerMetadata metadata, ConsumerTuning tuning)
    {
        var providerConfigs = metadata.ProviderConfigs;
        if (tuning.ProviderConfigs.Count != 0)
        {
            var merged = new Dictionary<Type, object>(metadata.ProviderConfigs);
            foreach (var (type, config) in tuning.ProviderConfigs)
            {
                merged[type] = config;
            }

            providerConfigs = merged;
        }

        return metadata with
        {
            Concurrency = tuning.Concurrency ?? metadata.Concurrency,
            Middleware = [.. metadata.Middleware.Union(tuning.Middleware)],
            ProviderConfigs = providerConfigs,
            InboxRetention = tuning.InboxRetention ?? metadata.InboxRetention,
            CircuitBreakerOverride = tuning.CircuitBreaker ?? metadata.CircuitBreakerOverride,
            FailurePolicy = tuning.FailurePolicy ?? metadata.FailurePolicy,
            RateLimit = tuning.RateLimit ?? metadata.RateLimit,
            Sequential = tuning.Sequential ?? metadata.Sequential,
            // Turning sequencing off turns parking off with it, so one setting is enough to disable both.
            KeyFailure = tuning.KeyFailure ?? (tuning.Sequential is false ? KeyFailure.Release : metadata.KeyFailure),
            Rehearse = tuning.Rehearse ?? metadata.Rehearse,
            BatchMaxSize = tuning.BatchMaxSize ?? metadata.BatchMaxSize,
            BatchMaxWait = tuning.BatchMaxWait ?? metadata.BatchMaxWait,
            BatchIntake = tuning.BatchIntake ?? metadata.BatchIntake,
            BatchMiddleware = [.. metadata.BatchMiddleware.Union(tuning.BatchMiddleware)],
            TransportName = tuning.Transport is { } transport
                ? MessagingSetupBuilder.IsDefaultTransport(transport)
                    ? null
                    : transport
                : metadata.TransportName,
        };
    }

    // An every-instance subscription belongs to one process and delivers at most once, with no inbox and no retry
    // backlog, so an inbox retention, a circuit breaker, or a failure policy on it would silently do nothing. Its
    // deliveries bypass the dispatch stage that orders by key, so sequencing would do nothing either, and with no inbox
    // transaction to roll back it is never rehearsed.
    private static bool _RejectDurableSettingsOnEveryInstance(
        ConsumerMetadata[] tuned,
        string identity,
        string source,
        ConsumerTuning tuning,
        List<string> errors,
        bool configuresFailurePolicy = false
    )
    {
        var setting =
            tuning.InboxRetention is not null ? "an inbox retention"
            : tuning.CircuitBreaker is not null ? "a circuit breaker"
            : tuning.FailurePolicy is not null || configuresFailurePolicy ? "a failure policy"
            : tuning.Sequential is true || tuning.KeyFailure is KeyFailure.Park ? "per-key sequencing"
            : tuning.Rehearse is not null ? "a rehearsal setting"
            : null;

        if (setting is null)
        {
            return false;
        }

        if (!tuned.Any(x => x.EveryInstance && string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal)))
        {
            return false;
        }

        errors.Add(
            $"{source} gives every-instance consumer '{identity}' {setting}. An every-instance subscription belongs to "
                + "one process and delivers at most once, with no inbox, retry, circuit breaker, per-key order, or "
                + "rehearsal."
        );

        return true;
    }

    // Batch limits and batch middleware are read only on the batch dispatch path, so on a consumer that handles one
    // message at a time they would silently do nothing.
    private static bool _RejectBatchSettingsOnSingleMessageConsumer(
        ConsumerMetadata[] tuned,
        string identity,
        string source,
        ConsumerTuning tuning,
        List<string> errors
    )
    {
        if (!tuning.TunesBatch)
        {
            return false;
        }

        if (tuned.Any(x => x.IsBatch && string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal)))
        {
            return false;
        }

        errors.Add(
            $"{source} gives consumer '{identity}' batch settings, but it handles one message at a time. Batch "
                + "limits and batch middleware apply only to a consumer that implements IConsumeBatch<TMessage>."
        );

        return true;
    }

    private static void _ApplyConfiguration(
        IConfiguration configuration,
        ConsumerMetadata[] tuned,
        HashSet<string> identities,
        List<string> errors
    )
    {
        foreach (var consumer in configuration.GetSection(TuningConfigurationSection).GetChildren())
        {
            var path = $"{TuningConfigurationSection}:{consumer.Key}";
            if (!identities.Contains(consumer.Key))
            {
                errors.Add(
                    $"Configuration '{path}' names consumer '{consumer.Key}', which no registered consumer declares."
                );
                continue;
            }

            var settings = _ReadConfiguredSettings(consumer, errors);
            if (settings.IsEmpty)
            {
                continue;
            }

            var tuning = new ConsumerTuning(
                consumer.Key,
                settings.Concurrency,
                Middleware: [],
                ProviderConfigs: new Dictionary<Type, object>(),
                settings.InboxRetention,
                settings.CircuitBreaker,
                RateLimit: settings.RateLimit,
                Sequential: settings.Sequential,
                Transport: settings.Transport
            )
            {
                BatchMaxSize = settings.BatchMaxSize,
                BatchMaxWait = settings.BatchMaxWait,
                BatchIntake = settings.BatchIntake,
                Rehearse = settings.Rehearse,
                KeyFailure = settings.KeyFailure,
            };

            if (
                _RejectDurableSettingsOnEveryInstance(
                    tuned,
                    consumer.Key,
                    $"Configuration '{path}'",
                    tuning,
                    errors,
                    configuresFailurePolicy: settings.FailurePolicy is not null
                )
                || _RejectBatchSettingsOnSingleMessageConsumer(
                    tuned,
                    consumer.Key,
                    $"Configuration '{path}'",
                    tuning,
                    errors
                )
            )
            {
                continue;
            }

            _Apply(tuned, consumer.Key, metadata => _Tune(metadata, tuning));

            if (settings.FailurePolicy is { } overrides)
            {
                _ApplyFailurePolicyOverrides(tuned, consumer.Key, $"{path}:FailurePolicy", overrides, errors);
            }
        }
    }

    // One identity can be declared on both the Bus and the Queue lane, each with its own policy, so the overrides are
    // applied to every entry's own definition. Entries that shared one definition keep sharing the overridden result.
    // The overrides are the same for every entry, so the first invalid result is reported once for the path.
    private static void _ApplyFailurePolicyOverrides(
        ConsumerMetadata[] tuned,
        string identity,
        string path,
        FailurePolicyOverrides overrides,
        List<string> errors
    )
    {
        var resolvedBySource = new Dictionary<FailurePolicyDefinition, FailurePolicyDefinition>(
            ReferenceEqualityComparer.Instance
        );

        for (var index = 0; index < tuned.Length; index++)
        {
            var metadata = tuned[index];
            if (!string.Equals(metadata.ConsumerIdentity, identity, StringComparison.Ordinal))
            {
                continue;
            }

            var source = metadata.FailurePolicy!;
            if (!resolvedBySource.TryGetValue(source, out var resolved))
            {
                try
                {
                    resolved = source.With(overrides);
                }
                catch (ArgumentException exception)
                {
                    errors.Add($"Configuration '{path}' does not describe a valid failure policy: {exception.Message}");
                    return;
                }

                resolvedBySource.Add(source, resolved);
            }

            tuned[index] = metadata with { FailurePolicy = resolved };
        }
    }

    private static ConfiguredSettings _ReadConfiguredSettings(IConfigurationSection consumer, List<string> errors)
    {
        byte? concurrency = null;
        TimeSpan? inboxRetention = null;
        ConsumerCircuitBreakerOptions? circuitBreaker = null;
        FailurePolicyOverrides? failurePolicy = null;
        ConsumerRateLimit? rateLimit = null;
        bool? sequential = null;
        KeyFailure? keyFailure = null;
        bool? rehearse = null;
        string? transport = null;
        int? batchMaxSize = null;
        TimeSpan? batchMaxWait = null;
        byte? batchIntake = null;

        foreach (var setting in consumer.GetChildren())
        {
            if (string.Equals(setting.Key, "Concurrency", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    byte.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    && value > 0
                )
                {
                    concurrency = value;
                }
                else
                {
                    errors.Add($"Configuration '{setting.Path}' must be an integer from 1 to {byte.MaxValue}.");
                }
            }
            else if (string.Equals(setting.Key, "InboxRetention", StringComparison.OrdinalIgnoreCase))
            {
                inboxRetention = _ReadInboxRetention(setting, errors);
            }
            else if (string.Equals(setting.Key, "CircuitBreaker", StringComparison.OrdinalIgnoreCase))
            {
                circuitBreaker = _ReadCircuitBreaker(setting, errors);
            }
            else if (string.Equals(setting.Key, "FailurePolicy", StringComparison.OrdinalIgnoreCase))
            {
                failurePolicy = _ReadFailurePolicy(setting, errors);
            }
            else if (string.Equals(setting.Key, "RateLimit", StringComparison.OrdinalIgnoreCase))
            {
                rateLimit = _ReadRateLimit(setting, errors);
            }
            else if (string.Equals(setting.Key, "Sequential", StringComparison.OrdinalIgnoreCase))
            {
                sequential = _ReadFlag(setting, errors);
            }
            else if (string.Equals(setting.Key, "KeyFailure", StringComparison.OrdinalIgnoreCase))
            {
                keyFailure = _ReadKeyFailure(setting, errors);
            }
            else if (string.Equals(setting.Key, "Rehearse", StringComparison.OrdinalIgnoreCase))
            {
                rehearse = _ReadFlag(setting, errors);
            }
            else if (string.Equals(setting.Key, "Batch", StringComparison.OrdinalIgnoreCase))
            {
                (batchMaxSize, batchMaxWait, batchIntake) = _ReadBatch(setting, errors);
            }
            else if (string.Equals(setting.Key, "Transport", StringComparison.OrdinalIgnoreCase))
            {
                if (MessagingSetupBuilder.IsValidTransportName(setting.Value))
                {
                    transport = setting.Value;
                }
                else
                {
                    errors.Add(
                        $"Configuration '{setting.Path}' must name a transport: letters, digits, '-', and '_', at most "
                            + $"{MessagingSetupBuilder.TransportNameMaxLength} characters."
                    );
                }
            }
            else
            {
                errors.Add(
                    $"Configuration '{setting.Path}' is not a consumer setting. The supported settings are "
                        + "Concurrency, InboxRetention, CircuitBreaker, FailurePolicy, RateLimit, Sequential, KeyFailure, "
                        + "Rehearse, Batch, and Transport."
                );
            }
        }

        return new ConfiguredSettings(
            concurrency,
            inboxRetention,
            circuitBreaker,
            failurePolicy,
            rateLimit,
            sequential,
            keyFailure,
            rehearse,
            transport,
            batchMaxSize,
            batchMaxWait,
            batchIntake
        );
    }

    private static bool? _ReadFlag(IConfigurationSection setting, List<string> errors)
    {
        if (bool.TryParse(setting.Value, out var enabled))
        {
            return enabled;
        }

        errors.Add($"Configuration '{setting.Path}' must be true or false.");

        return null;
    }

    // Matched by name, because Enum.TryParse also accepts a number.
    private static KeyFailure? _ReadKeyFailure(IConfigurationSection setting, List<string> errors)
    {
        if (string.Equals(setting.Value, nameof(KeyFailure.Release), StringComparison.OrdinalIgnoreCase))
        {
            return KeyFailure.Release;
        }

        if (string.Equals(setting.Value, nameof(KeyFailure.Park), StringComparison.OrdinalIgnoreCase))
        {
            return KeyFailure.Park;
        }

        errors.Add(
            $"Configuration '{setting.Path}' must be {nameof(KeyFailure.Release)} or {nameof(KeyFailure.Park)}."
        );

        return null;
    }

    // Each limit can be set alone; the others keep the Tune value, or the default.
    private static (int? MaxSize, TimeSpan? MaxWait, byte? Intake) _ReadBatch(
        IConfigurationSection section,
        List<string> errors
    )
    {
        var settings = section.GetChildren().ToArray();
        if (settings.Length == 0 || section.Value is not null)
        {
            errors.Add(
                $"Configuration '{section.Path}' must be a section containing at least one of MaxSize, MaxWait, or Intake."
            );
            return (null, null, null);
        }

        int? maxSize = null;
        TimeSpan? maxWait = null;
        byte? intake = null;

        foreach (var setting in settings)
        {
            if (string.Equals(setting.Key, "MaxSize", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    int.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
                    && size is >= 1 and <= ConsumerTuningBuilder.MaxBatchSize
                )
                {
                    maxSize = size;
                }
                else
                {
                    errors.Add(
                        $"Configuration '{setting.Path}' must be an integer from 1 to {ConsumerTuningBuilder.MaxBatchSize}."
                    );
                }
            }
            else if (string.Equals(setting.Key, "MaxWait", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    TimeSpan.TryParse(setting.Value, CultureInfo.InvariantCulture, out var wait)
                    && wait > TimeSpan.Zero
                )
                {
                    maxWait = wait;
                }
                else
                {
                    errors.Add($"Configuration '{setting.Path}' must be a positive duration such as '00:00:01'.");
                }
            }
            else if (string.Equals(setting.Key, "Intake", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    byte.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var messages)
                    && messages > 0
                )
                {
                    intake = messages;
                }
                else
                {
                    errors.Add($"Configuration '{setting.Path}' must be an integer from 1 to {byte.MaxValue}.");
                }
            }
            else
            {
                errors.Add(
                    $"Configuration '{setting.Path}' is not a batch setting. The supported settings are MaxSize, "
                        + "MaxWait, and Intake."
                );
            }
        }

        return (maxSize, maxWait, intake);
    }

    // The section names one algorithm, keyed like the ConsumerRateLimit factory that builds it, so a configured rate
    // reads the same as the code that would set it and two algorithms are never half-merged.
    private static ConsumerRateLimit? _ReadRateLimit(IConfigurationSection section, List<string> errors)
    {
        var algorithms = section.GetChildren().ToArray();
        if (algorithms.Length != 1 || section.Value is not null)
        {
            errors.Add(
                $"Configuration '{section.Path}' must hold exactly one of FixedWindow or TokenBucket, such as "
                    + "'FixedWindow:PermitLimit' and 'FixedWindow:Window'."
            );
            return null;
        }

        var algorithm = algorithms[0];
        if (string.Equals(algorithm.Key, nameof(ConsumerRateLimit.FixedWindow), StringComparison.OrdinalIgnoreCase))
        {
            if (!_HasOnlyRateLimitSettings(algorithm, ["PermitLimit", "Window"], errors))
            {
                return null;
            }

            var permitLimit = _ReadRateLimitCount(algorithm, "PermitLimit", errors);
            var window = _ReadRateLimitPeriod(algorithm, "Window", errors);

            return permitLimit is { } permits && window is { } length
                ? _CreateRateLimit(algorithm, () => ConsumerRateLimit.FixedWindow(permits, length), errors)
                : null;
        }

        if (string.Equals(algorithm.Key, nameof(ConsumerRateLimit.TokenBucket), StringComparison.OrdinalIgnoreCase))
        {
            if (!_HasOnlyRateLimitSettings(algorithm, ["TokenLimit", "TokensPerPeriod", "ReplenishmentPeriod"], errors))
            {
                return null;
            }

            var tokenLimit = _ReadRateLimitCount(algorithm, "TokenLimit", errors);
            var tokensPerPeriod = _ReadRateLimitCount(algorithm, "TokensPerPeriod", errors);
            var replenishmentPeriod = _ReadRateLimitPeriod(algorithm, "ReplenishmentPeriod", errors);

            return tokenLimit is { } limit && tokensPerPeriod is { } tokens && replenishmentPeriod is { } period
                ? _CreateRateLimit(algorithm, () => ConsumerRateLimit.TokenBucket(limit, tokens, period), errors)
                : null;
        }

        errors.Add(
            $"Configuration '{algorithm.Path}' is not a rate limit algorithm. The supported algorithms are FixedWindow "
                + "and TokenBucket."
        );

        return null;
    }

    private static bool _HasOnlyRateLimitSettings(
        IConfigurationSection algorithm,
        string[] supported,
        List<string> errors
    )
    {
        var valid = true;
        foreach (var setting in algorithm.GetChildren())
        {
            if (!supported.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(
                    $"Configuration '{setting.Path}' is not a {algorithm.Key} setting. The supported settings are "
                        + $"{string.Join(", ", supported)}."
                );
                valid = false;
            }
        }

        return valid;
    }

    // Range checks are left to the factory, so configuration and code reject the same values.
    private static int? _ReadRateLimitCount(IConfigurationSection algorithm, string name, List<string> errors)
    {
        var setting = algorithm.GetSection(name);
        if (int.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            return count;
        }

        errors.Add($"Configuration '{setting.Path}' must be an integer.");
        return null;
    }

    private static TimeSpan? _ReadRateLimitPeriod(IConfigurationSection algorithm, string name, List<string> errors)
    {
        var setting = algorithm.GetSection(name);
        if (TimeSpan.TryParse(setting.Value, CultureInfo.InvariantCulture, out var period))
        {
            return period;
        }

        errors.Add($"Configuration '{setting.Path}' must be a duration such as '00:00:01'.");
        return null;
    }

    private static ConsumerRateLimit? _CreateRateLimit(
        IConfigurationSection algorithm,
        Func<ConsumerRateLimit> create,
        List<string> errors
    )
    {
        try
        {
            return create();
        }
        catch (ArgumentException exception)
        {
            errors.Add($"Configuration '{algorithm.Path}' does not describe a valid rate limit: {exception.Message}");
            return null;
        }
    }

    // Only the numbers are configurable: fail rules are code, so they always come from the resolved policy.
    private static FailurePolicyOverrides? _ReadFailurePolicy(IConfigurationSection section, List<string> errors)
    {
        var settings = section.GetChildren().ToArray();
        if (settings.Length == 0 || section.Value is not null)
        {
            errors.Add(
                $"Configuration '{section.Path}' must be a section containing at least one of ImmediateRetries, "
                    + "DelayedRetries, DelayedInitialDelay, or DelayedMaxDelay."
            );
            return null;
        }

        return FailurePolicyOverrides.TryParse(
            settings.Select(setting => (setting.Key, setting.Path, setting.Value)),
            errors,
            out var overrides
        )
            ? overrides
            : null;
    }

    private static TimeSpan? _ReadInboxRetention(IConfigurationSection setting, List<string> errors)
    {
        if (TimeSpan.TryParse(setting.Value, CultureInfo.InvariantCulture, out var retention))
        {
            try
            {
                return ConsumerTuningBuilder.ValidateInboxRetention(retention);
            }
            catch (ArgumentException)
            {
                // Reported below with the configuration path, which the argument exception does not carry.
            }
        }

        errors.Add(
            $"Configuration '{setting.Path}' must be a positive whole-second duration such as '30.00:00:00', no "
                + "greater than Int32.MaxValue seconds."
        );

        return null;
    }

    private static ConsumerCircuitBreakerOptions? _ReadCircuitBreaker(
        IConfigurationSection section,
        List<string> errors
    )
    {
        var settings = section.GetChildren().ToArray();
        if (settings.Length == 0 || section.Value is not null)
        {
            errors.Add(
                $"Configuration '{section.Path}' must be a section containing at least one of Enabled, "
                    + "FailureThreshold, or OpenDuration."
            );
            return null;
        }

        var options = new ConsumerCircuitBreakerOptions();
        var valid = true;

        foreach (var setting in settings)
        {
            if (string.Equals(setting.Key, "Enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (bool.TryParse(setting.Value, out var enabled))
                {
                    options.Enabled = enabled;
                    continue;
                }

                errors.Add($"Configuration '{setting.Path}' must be true or false.");
            }
            else if (string.Equals(setting.Key, "FailureThreshold", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    int.TryParse(setting.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
                    && threshold > 0
                )
                {
                    options.FailureThreshold = threshold;
                    continue;
                }

                errors.Add($"Configuration '{setting.Path}' must be a positive integer.");
            }
            else if (string.Equals(setting.Key, "OpenDuration", StringComparison.OrdinalIgnoreCase))
            {
                if (
                    TimeSpan.TryParse(setting.Value, CultureInfo.InvariantCulture, out var openDuration)
                    && openDuration > TimeSpan.Zero
                )
                {
                    options.OpenDuration = openDuration;
                    continue;
                }

                errors.Add($"Configuration '{setting.Path}' must be a positive duration such as '00:00:30'.");
            }
            else
            {
                errors.Add(
                    $"Configuration '{setting.Path}' is not a circuit breaker setting. The supported settings are "
                        + "Enabled, FailureThreshold, and OpenDuration."
                );
            }

            valid = false;
        }

        return valid ? options : null;
    }

    private static void _Apply(
        ConsumerMetadata[] tuned,
        string identity,
        Func<ConsumerMetadata, ConsumerMetadata> apply
    )
    {
        for (var index = 0; index < tuned.Length; index++)
        {
            if (string.Equals(tuned[index].ConsumerIdentity, identity, StringComparison.Ordinal))
            {
                tuned[index] = apply(tuned[index]);
            }
        }
    }

    private readonly record struct ConfiguredSettings(
        byte? Concurrency,
        TimeSpan? InboxRetention,
        ConsumerCircuitBreakerOptions? CircuitBreaker,
        FailurePolicyOverrides? FailurePolicy,
        ConsumerRateLimit? RateLimit,
        bool? Sequential,
        KeyFailure? KeyFailure,
        bool? Rehearse,
        string? Transport,
        int? BatchMaxSize,
        TimeSpan? BatchMaxWait,
        byte? BatchIntake
    )
    {
        public bool IsEmpty =>
            Concurrency is null
            && InboxRetention is null
            && CircuitBreaker is null
            && FailurePolicy is null
            && RateLimit is null
            && Sequential is null
            && KeyFailure is null
            && Rehearse is null
            && Transport is null
            && BatchMaxSize is null
            && BatchMaxWait is null
            && BatchIntake is null;
    }
}

/// <summary>The host-level controls applied to the consumers when the consumer registry is built.</summary>
/// <param name="Tunings">Every <c>Tune</c> call, in registration order.</param>
/// <param name="ConsumeOnly">Every <c>ConsumeOnly</c> entry.</param>
/// <param name="Configuration">The host configuration that tunes consumers by identity, if any.</param>
/// <param name="DefaultFailurePolicy">The failure policy of a competing consumer that neither declares nor tunes one.</param>
internal sealed record MessagingHostControls(
    IReadOnlyList<ConsumerTuning> Tunings,
    IReadOnlyList<string> ConsumeOnly,
    IConfiguration? Configuration,
    FailurePolicyDefinition DefaultFailurePolicy
);
