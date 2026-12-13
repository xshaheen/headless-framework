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
    public void should_reject_a_cleanup_interval_that_is_not_positive()
    {
        _kit.Options.Cleanup.Interval = TimeSpan.Zero;

        new ClaimCheckOptionsValidator().Validate(_kit.Options).IsValid.Should().BeFalse();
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
