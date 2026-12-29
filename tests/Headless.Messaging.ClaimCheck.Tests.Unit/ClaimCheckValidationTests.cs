// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Messaging.ClaimCheck;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>The options validator and the startup validator: what each refuses, and that neither touches the store.</summary>
public sealed class ClaimCheckValidationTests : TestBase
{
    private readonly ClaimCheckTestKit _kit = new();

    [Fact]
    public void should_accept_a_container_and_a_positive_retention()
    {
        new ClaimCheckOptionsValidator().Validate(_kit.Options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("", 1, null, "Container")]
    [InlineData("my-bucket/claims", 1, null, "Container")]
    [InlineData("my-bucket\\claims", 1, null, "Container")]
    [InlineData(" claims", 1, null, "Container")]
    [InlineData("claims ", 1, null, "Container")]
    [InlineData(".", 1, null, "Container")]
    [InlineData("..", 1, null, "Container")]
    [InlineData("..claims", 1, null, "Container")]
    [InlineData("claims..", 1, null, "Container")]
    [InlineData("claims\0name", 1, null, "Container")]
    [InlineData("claims\nname", 1, null, "Container")]
    [InlineData("claims", 0, null, "Retention")]
    [InlineData("claims", -1, null, "Retention")]
    [InlineData("claims", 1, " ", "StorageKey")]
    public void should_reject_options_that_cannot_store_a_body(
        string container,
        int retentionDays,
        string? storageKey,
        string property
    )
    {
        // given
        var options = new ClaimCheckOptions
        {
            Container = container,
            Retention = TimeSpan.FromDays(retentionDays),
            StorageKey = storageKey,
        };

        // when
        var result = new ClaimCheckOptionsValidator().Validate(options);

        // then
        result.Errors.Should().Contain(error => error.PropertyName == property);
    }

    [Fact]
    public void should_reject_container_exceeding_cluster_duty_length_limit_or_unpaired_surrogate()
    {
        var maxContainer = new string('a', 200 - ClaimCheckCleanupService.DutyPrefix.Length);
        var tooLongContainer = new string('a', 200 - ClaimCheckCleanupService.DutyPrefix.Length + 1);

        var validOptions = new ClaimCheckOptions { Container = maxContainer, Retention = TimeSpan.FromDays(1) };
        var tooLongOptions = new ClaimCheckOptions { Container = tooLongContainer, Retention = TimeSpan.FromDays(1) };
        var unpairedSurrogateOptions = new ClaimCheckOptions
        {
            Container = "claims\uD800",
            Retention = TimeSpan.FromDays(1),
        };

        var validator = new ClaimCheckOptionsValidator();

        validator.Validate(validOptions).IsValid.Should().BeTrue();
        validator
            .Validate(tooLongOptions)
            .Errors.Should()
            .Contain(error => error.PropertyName == nameof(ClaimCheckOptions.Container));
        validator
            .Validate(unpairedSurrogateOptions)
            .Errors.Should()
            .Contain(error => error.PropertyName == nameof(ClaimCheckOptions.Container));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(4_294_967_294L, true)]
    [InlineData(4_294_967_295L, false)]
    public void should_validate_cleanup_interval_against_periodic_timer_bounds(long milliseconds, bool expectedValid)
    {
        _kit.Options.Cleanup.Interval = TimeSpan.FromMilliseconds(milliseconds);

        var result = new ClaimCheckOptionsValidator().Validate(_kit.Options);

        result.IsValid.Should().Be(expectedValid);
    }

    [Fact]
    public void should_reject_sub_millisecond_cleanup_interval()
    {
        _kit.Options.Cleanup.Interval = TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond - 1);

        var result = new ClaimCheckOptionsValidator().Validate(_kit.Options);

        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1_000, true)]
    [InlineData(1_001, false)]
    public void should_validate_cleanup_max_batches_per_run_bounds(int maxBatches, bool expectedValid)
    {
        _kit.Options.Cleanup.MaxBatchesPerRun = maxBatches;

        var result = new ClaimCheckOptionsValidator().Validate(_kit.Options);

        result.IsValid.Should().Be(expectedValid);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(600_000, true)]
    [InlineData(600_001, false)]
    public void should_validate_cleanup_max_run_duration_bounds(int milliseconds, bool expectedValid)
    {
        _kit.Options.Cleanup.MaxRunDuration = TimeSpan.FromMilliseconds(milliseconds);

        var result = new ClaimCheckOptionsValidator().Validate(_kit.Options);

        result.IsValid.Should().Be(expectedValid);
    }

    [Fact]
    public async Task should_pass_when_the_store_is_registered_and_the_retention_covers_the_window()
    {
        // given: 15 days of failed-message expiry, retention exactly that
        _kit.Options.Retention = TimeSpan.FromDays(15);
        _kit.Services.AddSingleton<IBlobStorage>(_kit.Storage);

        // when
        var validate = () => _Validator().ValidateAsync(AbortToken);

        // then
        await validate.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_fail_when_no_blob_storage_is_registered()
    {
        // when
        var validate = () => _Validator().ValidateAsync(AbortToken);

        // then
        (await validate.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("IBlobStorage");
    }

    [Fact]
    public async Task should_fail_when_the_keyed_store_the_options_name_is_not_registered()
    {
        // given: only the unkeyed store
        _kit.Options.StorageKey = "claims-store";
        _kit.Services.AddSingleton<IBlobStorage>(_kit.Storage);

        // when
        var validate = () => _Validator().ValidateAsync(AbortToken);

        // then
        (await validate.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("'claims-store'");
    }

    [Fact]
    public async Task should_fail_when_the_retention_is_shorter_than_the_replay_window()
    {
        // given
        _kit.Options.Retention = TimeSpan.FromDays(15) - TimeSpan.FromSeconds(1);
        _kit.Services.AddSingleton<IBlobStorage>(_kit.Storage);

        // when
        var validate = () => _Validator().ValidateAsync(AbortToken);

        // then
        (await validate.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("ClaimCheckOptions.Retention");
    }

    // A validator that resolved the store would fail here: the factory throws.
    [Fact]
    public async Task should_not_resolve_the_store()
    {
        // given
        _kit.Services.AddSingleton<IBlobStorage>(_ => throw new InvalidOperationException("resolved"));

        // when
        var validate = () => _Validator().ValidateAsync(AbortToken);

        // then
        await validate.Should().NotThrowAsync();
    }

    private ClaimCheckStartupValidator _Validator() =>
        new(_kit.Services.BuildServiceProvider(), Options.Create(_kit.Options), _kit.ReplayWindow());
}
