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
    // Check 1 — AutoRecoveryDelay > 5 minutes
    [Theory]
    [InlineData(true, 6, true)] // > 5-minute threshold
    [InlineData(false, 10, false)] // auto-recovery disabled
    [InlineData(true, 5, false)] // exactly the threshold — not exceeded
    public async Task should_evaluate_auto_recovery_delay_threshold(
        bool enableAutoRecovery,
        int delayMinutes,
        bool expectWarning
    )
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = enableAutoRecovery,
            AutoRecoveryDelay = TimeSpan.FromMinutes(delayMinutes),
        };

        var warnings = await _ValidateWarningsAsync(options);
        _AssertWarning(warnings, "AutoRecoveryDelayTooLarge", expectWarning);
    }

    // Check 6 — auto-recovery enabled but circuit breaker disabled
    [Theory]
    [InlineData(true, 0, true)] // breaker disabled — no bypass window
    [InlineData(false, 0, false)] // auto-recovery disabled
    [InlineData(true, 30, false)] // breaker on — bypass window exists
    public async Task should_evaluate_auto_recovery_circuit_breaker_pairing(
        bool enableAutoRecovery,
        int breakerSeconds,
        bool expectWarning
    )
    {
        var options = new HybridCacheOptions
        {
            EnableAutoRecovery = enableAutoRecovery,
            DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(breakerSeconds),
        };

        var warnings = await _ValidateWarningsAsync(options);
        _AssertWarning(warnings, "AutoRecoveryWithoutCircuitBreaker", expectWarning);
    }

    // Check 2 — FailSafeMaxDuration <= Duration
    [Theory]
    [InlineData(true, 10, 10, true)] // equal — no reserve
    [InlineData(true, 10, 5, true)] // less — definitely no reserve
    [InlineData(true, 10, 60, false)] // proper reserve
    [InlineData(false, 10, 5, false)] // fail-safe disabled
    public async Task should_evaluate_fail_safe_max_duration_against_duration(
        bool isFailSafeEnabled,
        int durationMinutes,
        int maxDurationMinutes,
        bool expectWarning
    )
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(durationMinutes),
                IsFailSafeEnabled = isFailSafeEnabled,
                FailSafeMaxDuration = TimeSpan.FromMinutes(maxDurationMinutes),
            },
        };

        var warnings = await _ValidateWarningsAsync(options);
        _AssertWarning(warnings, "FailSafeMaxDurationNotBeyondDuration", expectWarning);
    }

    // Check 3 — FactorySoftTimeout finite but IsFailSafeEnabled = false
    [Theory]
    [InlineData(500, false, true)] // finite soft timeout with fail-safe off
    [InlineData(500, true, false)] // finite soft timeout with fail-safe on
    [InlineData(-1, false, false)] // infinite soft timeout
    public async Task should_evaluate_soft_timeout_without_fail_safe(
        int softTimeoutSeconds,
        bool isFailSafeEnabled,
        bool expectWarning
    )
    {
        var entryOptions = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = isFailSafeEnabled,
            FactorySoftTimeout =
                softTimeoutSeconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(softTimeoutSeconds),
        };

        if (isFailSafeEnabled)
        {
            entryOptions = entryOptions with
            {
                FailSafeMaxDuration = TimeSpan.FromHours(1),
                BackgroundFactoryCeiling = TimeSpan.FromSeconds(30),
            };
        }

        var warnings = await _ValidateWarningsAsync(new HybridCacheOptions { DefaultEntryOptions = entryOptions });
        _AssertWarning(warnings, "FactorySoftTimeoutInertWithoutFailSafe", expectWarning);
    }

    // Check 4 — EagerRefreshThreshold >= 0.95
    [Theory]
    [InlineData(0.95f, true)] // exactly at the limit
    [InlineData(0.99f, true)] // above the limit
    [InlineData(0.80f, false)] // below the limit
    [InlineData(null, false)] // not set
    public async Task should_evaluate_eager_refresh_threshold(float? threshold, bool expectWarning)
    {
        var options = new HybridCacheOptions
        {
            DefaultEntryOptions = new CacheEntryOptions
            {
                Duration = TimeSpan.FromMinutes(5),
                EagerRefreshThreshold = threshold,
            },
        };

        var warnings = await _ValidateWarningsAsync(options);
        _AssertWarning(warnings, "EagerRefreshThresholdTooHigh", expectWarning);
    }

    [Fact]
    public async Task should_emit_no_entry_option_warnings_when_default_entry_options_not_set()
    {
        var warnings = await _ValidateWarningsAsync(new HybridCacheOptions());

        warnings
            .Should()
            .NotContain([
                "FailSafeMaxDurationNotBeyondDuration",
                "FactorySoftTimeoutInertWithoutFailSafe",
                "EagerRefreshThresholdTooHigh",
            ]);
    }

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

        var warnings = await _ValidateWarningsAsync(options);

        warnings.Should().Contain("AutoRecoveryDelayTooLarge");
        warnings.Should().Contain("FailSafeMaxDurationNotBeyondDuration");
        warnings.Should().Contain("EagerRefreshThresholdTooHigh");
        warnings.Should().NotContain("FactorySoftTimeoutInertWithoutFailSafe");
    }

    [Fact]
    public async Task should_advise_a_named_instance_using_its_own_options()
    {
        var options = new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryDelay = TimeSpan.FromMinutes(6) };

        var warnings = await _ValidateWarningsAsync(options, instanceName: "products");

        warnings.Should().Contain("AutoRecoveryDelayTooLarge");
    }

    private static async Task<string[]> _ValidateWarningsAsync(HybridCacheOptions options, string? instanceName = null)
    {
        using var logs = new RecordingLoggerProvider();
        var advisor = new HybridCacheBestPracticesAdvisor(
            options,
            logs.CreateLogger<HybridCacheBestPracticesAdvisor>(),
            instanceName: instanceName
        );
        await advisor.ValidateAsync(AbortToken);
        return [.. logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.EventId.Name).OfType<string>()];
    }

    private static void _AssertWarning(string[] warnings, string eventName, bool expected)
    {
        if (expected)
        {
            warnings.Should().Contain(eventName);
        }
        else
        {
            warnings.Should().NotContain(eventName);
        }
    }
}
