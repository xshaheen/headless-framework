// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation.TestHelper;
using Headless.Hosting;
using Headless.Idempotency;

namespace Tests;

public sealed class HttpIdempotencyOptionsValidatorTests
{
    private readonly HttpIdempotencyOptionsValidator _sut = new();

    [Fact]
    public void should_pass_for_default_options()
    {
        var result = _sut.TestValidate(new HttpIdempotencyOptions());

        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void should_fail_when_retention_is_zero()
    {
        var options = _CreateValidOptions();
        options.Retention = TimeSpan.Zero;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.Retention);
    }

    [Fact]
    public void should_fail_when_retention_is_negative()
    {
        var options = _CreateValidOptions();
        options.Retention = TimeSpan.FromDays(-1);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.Retention);
    }

    [Fact]
    public void should_fail_when_retention_is_below_one_microsecond()
    {
        var below = _CreateValidOptions();
        below.Retention = TimeSpan.FromTicks(5);

        var exact = _CreateValidOptions();
        exact.Retention = TimeSpan.FromMicroseconds(1);

        _sut.TestValidate(below).ShouldHaveValidationErrorFor(x => x.Retention);
        _sut.TestValidate(exact).ShouldNotHaveValidationErrorFor(x => x.Retention);
    }

    [Fact]
    public void should_fail_when_retention_exceeds_max_retention_window()
    {
        var above = _CreateValidOptions();
        above.Retention = TimeSpan.MaxValue;

        var atLimit = _CreateValidOptions();
        atLimit.Retention = RetentionBatchOptions.MaxRetentionWindow;

        _sut.TestValidate(above).ShouldHaveValidationErrorFor(x => x.Retention);
        _sut.TestValidate(atLimit).ShouldNotHaveValidationErrorFor(x => x.Retention);
    }

    [Fact]
    public void should_fail_when_max_body_size_is_zero()
    {
        var options = _CreateValidOptions();
        options.MaxBodySizeForHashing = 0;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.MaxBodySizeForHashing);
    }

    [Fact]
    public void should_fail_when_max_body_size_is_negative()
    {
        var options = _CreateValidOptions();
        options.MaxBodySizeForHashing = -1;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.MaxBodySizeForHashing);
    }

    [Fact]
    public void should_fail_when_max_body_size_exceeds_64_mib()
    {
        var options = _CreateValidOptions();
        options.MaxBodySizeForHashing = (64 * 1024 * 1024) + 1;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.MaxBodySizeForHashing);
    }

    [Fact]
    public void should_pass_when_max_body_size_is_exactly_64_mib()
    {
        var options = _CreateValidOptions();
        options.MaxBodySizeForHashing = 64 * 1024 * 1024;

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.MaxBodySizeForHashing);
    }

    [Fact]
    public void should_fail_when_request_body_buffer_threshold_is_zero()
    {
        var options = _CreateValidOptions();
        options.RequestBodyBufferThreshold = 0;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.RequestBodyBufferThreshold);
    }

    [Fact]
    public void should_fail_when_request_body_buffer_threshold_exceeds_64_mib_plus_one_byte()
    {
        var options = _CreateValidOptions();
        options.RequestBodyBufferThreshold = (64 * 1024 * 1024) + 2;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.RequestBodyBufferThreshold);
    }

    [Fact]
    public void should_pass_when_request_body_buffer_threshold_is_64_mib_plus_one_byte()
    {
        var options = _CreateValidOptions();
        options.RequestBodyBufferThreshold = (64 * 1024 * 1024) + 1;

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.RequestBodyBufferThreshold);
    }

    [Fact]
    public void should_copy_request_body_buffer_threshold_when_cloned_for_endpoint_options()
    {
        var options = _CreateValidOptions();
        options.RequestBodyBufferThreshold = 64 * 1024;

        var clone = options.Clone();

        clone.RequestBodyBufferThreshold.Should().Be(options.RequestBodyBufferThreshold);
    }

    [Fact]
    public void should_fail_when_in_flight_lock_timeout_is_zero()
    {
        var options = _CreateValidOptions();
        options.InFlightLockTimeout = TimeSpan.Zero;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.InFlightLockTimeout);
    }

    [Fact]
    public void should_fail_when_header_name_is_empty()
    {
        var options = _CreateValidOptions();
        options.HeaderName = string.Empty;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.HeaderName);
    }

    [Fact]
    public void should_fail_when_header_name_is_null()
    {
        var options = _CreateValidOptions();
        options.HeaderName = null!;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.HeaderName);
    }

    [Fact]
    public void should_fail_when_methods_is_empty()
    {
        var options = _CreateValidOptions();
        options.Methods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.Methods);
    }

    [Fact]
    public void should_fail_when_methods_contains_get()
    {
        var options = _CreateValidOptions();
        options.Methods = new HashSet<string>(["GET"], StringComparer.OrdinalIgnoreCase);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor("Methods[0]");
    }

    [Fact]
    public void should_fail_when_methods_contains_unrecognized_method()
    {
        var options = _CreateValidOptions();
        options.Methods = new HashSet<string>(["FROBNICATE"], StringComparer.OrdinalIgnoreCase);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor("Methods[0]");
    }

    [Fact]
    public void should_fail_when_replay_allowlist_is_null()
    {
        var options = _CreateValidOptions();
        options.ReplayHeaderAllowlist = null!;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.ReplayHeaderAllowlist);
    }

    [Fact]
    public void should_pass_when_replay_allowlist_is_empty()
    {
        var options = _CreateValidOptions();
        options.ReplayHeaderAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.ReplayHeaderAllowlist);
    }

    [Fact]
    public void should_fail_when_mismatch_status_code_is_invalid()
    {
        var options = _CreateValidOptions();
        options.MismatchStatusCode = 400;

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.MismatchStatusCode);
    }

    [Fact]
    public void should_pass_when_mismatch_status_code_is_409()
    {
        var options = _CreateValidOptions();
        options.MismatchStatusCode = 409;

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.MismatchStatusCode);
    }

    [Fact]
    public void should_pass_when_mismatch_status_code_is_422()
    {
        var options = _CreateValidOptions();
        options.MismatchStatusCode = 422;

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.MismatchStatusCode);
    }

    [Fact]
    public void should_fail_when_wait_and_replay_with_lock_timeout_exceeding_1_minute()
    {
        var options = _CreateValidOptions();
        options.InFlightStrategy = InFlightStrategy.WaitAndReplay;
        options.InFlightLockTimeout = TimeSpan.FromMinutes(10);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.InFlightLockTimeout);
    }

    [Fact]
    public void should_pass_when_wait_and_replay_with_lock_timeout_within_1_minute()
    {
        var options = _CreateValidOptions();
        options.InFlightStrategy = InFlightStrategy.WaitAndReplay;
        options.InFlightLockTimeout = TimeSpan.FromSeconds(30);

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.InFlightLockTimeout);
    }

    [Fact]
    public void should_pass_when_lock_timeout_exceeds_1_minute_with_reject_strategy()
    {
        // The 1-minute cap only applies to WaitAndReplay; Reject never waits.
        var options = _CreateValidOptions();
        options.InFlightStrategy = InFlightStrategy.Reject;
        options.InFlightLockTimeout = TimeSpan.FromMinutes(10);

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveValidationErrorFor(x => x.InFlightLockTimeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(3_600_001)]
    public void should_fail_when_in_flight_lease_is_outside_one_second_to_one_hour(int milliseconds)
    {
        var options = _CreateValidOptions();
        options.InFlightLease = TimeSpan.FromMilliseconds(milliseconds);

        var result = _sut.TestValidate(options);

        result.ShouldHaveValidationErrorFor(x => x.InFlightLease);
    }

    [Fact]
    public void should_default_to_throw_on_store_error_and_24_hour_retention()
    {
        var options = new HttpIdempotencyOptions();

        options.OnStoreError.Should().Be(OnStoreErrorBehavior.Throw);
        options.Retention.Should().Be(TimeSpan.FromHours(24));
        options.InFlightLease.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void should_copy_renamed_options_when_cloned_for_endpoint_options()
    {
        var options = new HttpIdempotencyOptions
        {
            Retention = TimeSpan.FromHours(3),
            InFlightLease = TimeSpan.FromSeconds(45),
            OnStoreError = OnStoreErrorBehavior.FailOpen,
        };

        var clone = options.Clone();

        clone.Retention.Should().Be(TimeSpan.FromHours(3));
        clone.InFlightLease.Should().Be(TimeSpan.FromSeconds(45));
        clone.OnStoreError.Should().Be(OnStoreErrorBehavior.FailOpen);
    }

    [Fact]
    public void should_pass_when_all_nullable_delegates_are_null()
    {
        var options = _CreateValidOptions();
        options.KeyDeriver = null;
        options.RequestFingerprint = null;
        options.ShouldApply = null;
        options.ShouldCacheResponse = null;

        var result = _sut.TestValidate(options);

        result.ShouldNotHaveAnyValidationErrors();
    }

    private static HttpIdempotencyOptions _CreateValidOptions()
    {
        return new();
    }
}
