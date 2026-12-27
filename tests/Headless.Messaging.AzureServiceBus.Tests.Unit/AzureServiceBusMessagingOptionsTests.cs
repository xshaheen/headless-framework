// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Core;
using Headless.Messaging.AzureServiceBus;

namespace Tests;

public sealed class AzureServiceBusMessagingOptionsTests
{
    [Fact]
    public void should_have_documented_defaults()
    {
        // given, when
        var options = new AzureServiceBusMessagingOptions();

        // then
        options.TopicPath.Should().Be(AzureServiceBusMessagingOptions.DefaultTopicPath).And.Be("messaging");
        options.SubscriptionAutoDeleteOnIdle.Should().Be(TimeSpan.MaxValue);
        options.SubscriptionMessageLockDuration.Should().Be(TimeSpan.FromSeconds(60));
        options.SubscriptionDefaultMessageTimeToLive.Should().Be(TimeSpan.MaxValue);
        options.SubscriptionMaxDeliveryCount.Should().Be(10);
        options.PrefetchCount.Should().Be(0);
        options.ClientOptions.Should().BeNull();
        options.MaxAutoLockRenewalDuration.Should().Be(TimeSpan.FromMinutes(5));
        options.EnableSessions.Should().BeFalse();
        options.TokenCredential.Should().BeNull();
        options.AdministrationConnectionString.Should().BeNull();
        options.DefaultCorrelationHeaders.Should().BeEmpty();
        options.CustomHeadersBuilder.Should().BeNull();
        options.SqlFilters.Should().BeEmpty();
    }

    [Fact]
    public void should_configure_custom_producer()
    {
        // given
        var options = new AzureServiceBusMessagingOptions();

        // when
        options.ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created"));

        // then
        options.CustomProducers.Should().ContainSingle();
        var producer = options.CustomProducers.Single();
        producer.TopicPath.Should().Be("entity-created");
        producer.MessageTypeName.Should().Be(nameof(EntityCreated));
    }

    [Fact]
    public void should_configure_custom_producer_with_subscription()
    {
        // given
        var options = new AzureServiceBusMessagingOptions();

        // when
        options.ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created").WithSubscription());

        // then
        var producer = options.CustomProducers.Single();
        producer.CreateSubscription.Should().BeTrue();
    }

    [Fact]
    public void should_configure_multiple_custom_producers()
    {
        // given
        var options = new AzureServiceBusMessagingOptions();

        // when
        options
            .ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created"))
            .ConfigureCustomProducer<EntityDeleted>(cfg => cfg.UseTopic("entity-deleted"));

        // then
        options.CustomProducers.Should().HaveCount(2);
        options.CustomProducers.Should().Contain(p => p.MessageTypeName == nameof(EntityCreated));
        options.CustomProducers.Should().Contain(p => p.MessageTypeName == nameof(EntityDeleted));
    }

    [Fact]
    public void should_reject_a_negative_prefetch_count()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
            PrefetchCount = -1,
        };

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .ContainSingle(e => e.PropertyName == nameof(AzureServiceBusMessagingOptions.PrefetchCount));
    }

    [Fact]
    public void should_reject_two_custom_producers_for_one_message_type()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
        };
        options
            .ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created"))
            .ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created-again"));

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .ContainSingle(e => e.PropertyName == nameof(AzureServiceBusMessagingOptions.CustomProducers));
    }

    [Fact]
    public void should_accept_custom_producers_for_distinct_message_types()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
        };
        options
            .ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created"))
            .ConfigureCustomProducer<EntityDeleted>(cfg => cfg.UseTopic("entity-deleted"));

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_a_blank_administration_connection_string(string administrationConnectionString)
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
            AdministrationConnectionString = administrationConnectionString,
        };

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result
            .Errors.Should()
            .ContainSingle(e =>
                e.PropertyName == nameof(AzureServiceBusMessagingOptions.AdministrationConnectionString)
            );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Endpoint=sb://localhost:5300;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;")]
    public void should_accept_an_unset_or_filled_administration_connection_string(
        string? administrationConnectionString
    )
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://localhost;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;",
            AdministrationConnectionString = administrationConnectionString,
        };

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_still_require_main_authentication_when_only_the_administration_connection_string_is_set()
    {
        // given
        var options = new AzureServiceBusMessagingOptions
        {
            AdministrationConnectionString =
                "Endpoint=sb://localhost:5300;SharedAccessKeyName=k;SharedAccessKey=v;UseDevelopmentEmulator=true;",
        };

        // when
        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public void should_reject_mixed_authentication_modes(
        bool setConnectionString,
        bool setNamespace,
        bool setTokenCredential
    )
    {
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = setConnectionString
                ? "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v"
                : null,
            Namespace = setNamespace ? "ns.servicebus.windows.net" : null,
            TokenCredential = setTokenCredential ? Substitute.For<TokenCredential>() : null,
        };

        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_accept_namespace_with_token_credential_alone()
    {
        var options = new AzureServiceBusMessagingOptions
        {
            Namespace = "ns.servicebus.windows.net",
            TokenCredential = Substitute.For<TokenCredential>(),
        };

        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_custom_producer_with_blank_topic_path(string? topicPath)
    {
        var options = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
        };
        options.CustomProducers.Add(new ServiceBusProducerDescriptor("Order", topicPath!));

        var result = new AzureServiceBusMessagingOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_reject_out_of_range_timespan_options()
    {
        static AzureServiceBusMessagingOptions valid() =>
            new()
            {
                ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
            };

        var validator = new AzureServiceBusMessagingOptionsValidator();

        var shortIdle = valid();
        shortIdle.SubscriptionAutoDeleteOnIdle = TimeSpan.FromMinutes(4);
        validator.Validate(shortIdle).IsValid.Should().BeFalse();

        var zeroLock = valid();
        zeroLock.SubscriptionMessageLockDuration = TimeSpan.Zero;
        validator.Validate(zeroLock).IsValid.Should().BeFalse();

        var longLock = valid();
        longLock.SubscriptionMessageLockDuration = TimeSpan.FromMinutes(6);
        validator.Validate(longLock).IsValid.Should().BeFalse();

        var zeroTtl = valid();
        zeroTtl.SubscriptionDefaultMessageTimeToLive = TimeSpan.Zero;
        validator.Validate(zeroTtl).IsValid.Should().BeFalse();

        var negativeRenewal = valid();
        negativeRenewal.MaxAutoLockRenewalDuration = TimeSpan.FromSeconds(-5);
        validator.Validate(negativeRenewal).IsValid.Should().BeFalse();

        var zeroSessionIdle = valid();
        zeroSessionIdle.SessionIdleTimeout = TimeSpan.Zero;
        validator.Validate(zeroSessionIdle).IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_accept_documented_boundary_timespan_options()
    {
        var validator = new AzureServiceBusMessagingOptionsValidator();

        var infiniteRenewal = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
            SubscriptionAutoDeleteOnIdle = TimeSpan.FromMinutes(5),
            SubscriptionMessageLockDuration = TimeSpan.FromMinutes(5),
            SubscriptionDefaultMessageTimeToLive = TimeSpan.FromSeconds(1),
            MaxAutoLockRenewalDuration = Timeout.InfiniteTimeSpan,
            SessionIdleTimeout = TimeSpan.FromSeconds(1),
        };
        validator.Validate(infiniteRenewal).IsValid.Should().BeTrue();

        var zeroRenewal = new AzureServiceBusMessagingOptions
        {
            ConnectionString = "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
            MaxAutoLockRenewalDuration = TimeSpan.Zero,
        };
        validator.Validate(zeroRenewal).IsValid.Should().BeTrue();
    }
}
