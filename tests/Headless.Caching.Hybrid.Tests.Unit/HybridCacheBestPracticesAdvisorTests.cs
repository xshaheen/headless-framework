// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Verifies that the startup best-practices advisor emits the expected <see cref="LogLevel.Warning"/>
/// log events for questionable-but-valid <see cref="HybridCacheOptions"/> configurations, and that it
/// stays silent on a well-formed configuration.
/// </summary>
public sealed class HybridCacheBestPracticesAdvisorTests : TestBase
{
    // ────────────────────────────────────────────────────────────
    // Check 1 — AutoRecoveryDelay > 5 minutes
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_warn_when_auto_recovery_enabled_and_delay_exceeds_threshold()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = true,
            AutoRecoveryDelay = TimeSpan.FromMinutes(6), // > 5-minute threshold
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryDelayTooLarge").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_warn_when_auto_recovery_disabled_even_if_delay_exceeds_threshold()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = false,
            AutoRecoveryDelay = TimeSpan.FromMinutes(10),
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryDelayTooLarge").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_warn_when_auto_recovery_delay_is_within_threshold()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = true,
            AutoRecoveryDelay = TimeSpan.FromMinutes(5), // exactly the threshold — not exceeded
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryDelayTooLarge").Should().BeFalse();
    }

    // ────────────────────────────────────────────────────────────
    // Check 6 — auto-recovery enabled but circuit breaker disabled
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_warn_when_auto_recovery_enabled_but_circuit_breaker_disabled()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = true,
            DistributedCacheCircuitBreakerDuration = TimeSpan.Zero, // breaker disabled (the default) — no bypass window
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryWithoutCircuitBreaker").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_warn_about_circuit_breaker_when_auto_recovery_disabled()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = false,
            DistributedCacheCircuitBreakerDuration = TimeSpan.Zero,
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryWithoutCircuitBreaker").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_warn_when_auto_recovery_paired_with_a_circuit_breaker()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = true,
            DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30), // breaker on — bypass window exists
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryWithoutCircuitBreaker").Should().BeFalse();
    }

    // ────────────────────────────────────────────────────────────
    // Check 2 — FailSafeMaxDuration <= Duration
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_warn_when_fail_safe_enabled_but_max_duration_not_beyond_duration()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(10),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromMinutes(10), // equal — no reserve
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FailSafeMaxDurationNotBeyondDuration").Should().BeTrue();
    }

    [Fact]
    public async Task should_warn_when_fail_safe_max_duration_less_than_duration()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(10),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromMinutes(5), // less — definitely no reserve
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FailSafeMaxDurationNotBeyondDuration").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_warn_when_fail_safe_max_duration_exceeds_duration()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(10),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromHours(1), // proper reserve
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FailSafeMaxDurationNotBeyondDuration").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_warn_when_fail_safe_disabled_even_if_max_duration_not_beyond()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(10),
                IsFailSafeEnabled = false,
                FailSafeMaxDuration = TimeSpan.FromMinutes(5),
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FailSafeMaxDurationNotBeyondDuration").Should().BeFalse();
    }

    // ────────────────────────────────────────────────────────────
    // Check 3 — FactorySoftTimeout finite but IsFailSafeEnabled = false
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_warn_when_soft_timeout_set_but_fail_safe_disabled()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                FactorySoftTimeout = TimeSpan.FromSeconds(500),
                IsFailSafeEnabled = false,
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FactorySoftTimeoutInertWithoutFailSafe").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_warn_when_soft_timeout_set_and_fail_safe_enabled()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromHours(1),
                FactorySoftTimeout = TimeSpan.FromSeconds(500),
                BackgroundFactoryCeiling = TimeSpan.FromSeconds(30),
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FactorySoftTimeoutInertWithoutFailSafe").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_warn_when_soft_timeout_is_infinite()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                FactorySoftTimeout = Timeout.InfiniteTimeSpan,
                IsFailSafeEnabled = false,
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "FactorySoftTimeoutInertWithoutFailSafe").Should().BeFalse();
    }

    // ────────────────────────────────────────────────────────────
    // Check 4 — EagerRefreshThreshold >= 0.95
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_warn_when_eager_refresh_threshold_at_or_above_limit()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                EagerRefreshThreshold = 0.95f, // exactly at the limit
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "EagerRefreshThresholdTooHigh").Should().BeTrue();
    }

    [Fact]
    public async Task should_warn_when_eager_refresh_threshold_above_limit()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                EagerRefreshThreshold = 0.99f,
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "EagerRefreshThresholdTooHigh").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_warn_when_eager_refresh_threshold_below_limit()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                EagerRefreshThreshold = 0.80f,
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "EagerRefreshThresholdTooHigh").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_warn_when_eager_refresh_threshold_not_set()
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "EagerRefreshThresholdTooHigh").Should().BeFalse();
    }

    // ────────────────────────────────────────────────────────────
    // Silence — no DefaultEntryOptions
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_emit_no_entry_option_warnings_when_default_entry_options_not_set()
    {
        var options = new HybridCacheOptions(); // DefaultEntryOptions is null

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _Warnings(logs)
            .Should()
            .NotContain(e =>
                e.Name == "FailSafeMaxDurationNotBeyondDuration"
                || e.Name == "FactorySoftTimeoutInertWithoutFailSafe"
                || e.Name == "EagerRefreshThresholdTooHigh"
            );
    }

    // ────────────────────────────────────────────────────────────
    // Multiple warnings can fire together
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_emit_all_applicable_warnings_for_maximally_misconfigured_options()
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = true,
            AutoRecoveryDelay = TimeSpan.FromHours(1), // check 1
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(10),
                IsFailSafeEnabled = true,
                FailSafeMaxDuration = TimeSpan.FromMinutes(5), // check 2
                FactorySoftTimeout = Timeout.InfiniteTimeSpan, // not check 3 (infinite)
                EagerRefreshThreshold = 0.98f, // check 4
            },
        };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger);

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryDelayTooLarge").Should().BeTrue();
        _HasWarning(logs, "FailSafeMaxDurationNotBeyondDuration").Should().BeTrue();
        _HasWarning(logs, "EagerRefreshThresholdTooHigh").Should().BeTrue();
        // FactorySoftTimeoutInertWithoutFailSafe is NOT raised: IsFailSafeEnabled=true here
        _HasWarning(logs, "FactorySoftTimeoutInertWithoutFailSafe").Should().BeFalse();
    }

    // (Check 5 — "no invalidation consumer registered" — was removed: a host without a backplane fails its startup
    // check instead, so the advisor no longer carries that input. Coverage lives in
    // HybridCacheBackplaneRegistrationTests.)

    // ────────────────────────────────────────────────────────────
    // Named instances — the advisor inspects the named options (re-review N14)
    // ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_advise_a_named_instance_using_its_own_options()
    {
        // A per-named-instance advisor inspects that instance's options; the instance-name logging scope must not
        // suppress advising.
        var options = new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryDelay = TimeSpan.FromMinutes(6) };

        using var logs = new RecordingLoggerProvider();
        var logger = logs.CreateLogger<HybridCacheBestPracticesAdvisor>();
        var advisor = new HybridCacheBestPracticesAdvisor(options, logger, instanceName: "products");

        await advisor.ValidateAsync(AbortToken);

        _HasWarning(logs, "AutoRecoveryDelayTooLarge").Should().BeTrue();
    }

    private static IEnumerable<EventId> _Warnings(RecordingLoggerProvider logs)
    {
        return logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.EventId);
    }

    private static bool _HasWarning(RecordingLoggerProvider logs, string eventName)
    {
        return logs.Entries.Any(e =>
            e.Level == LogLevel.Warning && string.Equals(e.EventId.Name, eventName, StringComparison.Ordinal)
        );
    }
}
