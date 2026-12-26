// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Tests.Guarantees;

namespace Tests.Configuration;

public sealed class MessagingOptionsValidationTests : TestBase
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    public void should_validate_all_history_retentions_as_positive_without_default_floor(int days)
    {
        var options = new MessagingOptions
        {
            InboxCleanupReceiptRetention = TimeSpan.FromDays(days),
            InboxCleanupAuditRetention = TimeSpan.FromDays(days),
            InboxOperatorReceiptRetention = TimeSpan.FromDays(days),
            InboxOperatorAuditRetention = TimeSpan.FromDays(days),
        };
        var result = new MessagingOptionsValidator().Validate(options);
        var properties = new[]
        {
            nameof(options.InboxCleanupReceiptRetention),
            nameof(options.InboxCleanupAuditRetention),
            nameof(options.InboxOperatorReceiptRetention),
            nameof(options.InboxOperatorAuditRetention),
        };
        foreach (var property in properties)
        {
            result
                .Errors.Exists(x => string.Equals(x.PropertyName, property, StringComparison.Ordinal))
                .Should()
                .Be(days <= 0);
        }
    }

    [Fact]
    public void should_default_history_retention_to_finite_independent_lifetimes()
    {
        var options = new MessagingOptions();
        options.InboxCleanupReceiptRetention.Should().Be(TimeSpan.FromDays(7));
        options.InboxCleanupAuditRetention.Should().Be(TimeSpan.FromDays(7));
        options.InboxOperatorReceiptRetention.Should().Be(TimeSpan.FromDays(30));
        options.InboxOperatorAuditRetention.Should().Be(TimeSpan.FromDays(90));
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(300, 0)]
    [InlineData(300, -1)]
    [InlineData(300, 100001)]
    public void should_reject_invalid_orphan_probe_options(int seconds, int batchSize)
    {
        var result = new MessagingOptionsValidator().Validate(
            new MessagingOptions
            {
                OrphanProbeInterval = TimeSpan.FromSeconds(seconds),
                OrphanProbeBatchSize = batchSize,
            }
        );
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_wait_a_day_for_a_missing_subscription_by_default()
    {
        var options = new MessagingOptions();

        options.MissingSubscriptionTimeout.Should().Be(TimeSpan.FromHours(24));
        new MessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3651)]
    public void should_reject_a_missing_subscription_timeout_the_store_cannot_count(int days)
    {
        // Past about ten years the store would subtract the limit from its clock and leave the range it can hold.
        var options = new MessagingOptions { MissingSubscriptionTimeout = TimeSpan.FromDays(days) };

        var result = new MessagingOptionsValidator().Validate(options);

        result
            .Errors.Should()
            .ContainSingle()
            .Which.PropertyName.Should()
            .Be(nameof(MessagingOptions.MissingSubscriptionTimeout));
    }

    [Theory]
    [InlineData("prod.")]
    [InlineData(".prod")]
    [InlineData("prod..eu")]
    [InlineData("prod eu")]
    [InlineData("prod:eu")]
    public void should_reject_a_message_name_prefix_that_breaks_the_name_rules(string prefix)
    {
        var options = new MessagingOptions { MessageNamePrefix = prefix };

        var result = new MessagingOptionsValidator().Validate(options);

        result
            .Errors.Should()
            .ContainSingle()
            .Which.PropertyName.Should()
            .Be(nameof(MessagingOptions.MessageNamePrefix));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("prod")]
    [InlineData("prod.eu-west_1")]
    public void should_accept_a_message_name_prefix_that_is_blank_or_follows_the_name_rules(string? prefix)
    {
        var options = new MessagingOptions { MessageNamePrefix = prefix };

        new MessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_validate_topic_name_length()
    {
        // given
        var options = _CreateBuilder();
        var longTopic = new string('a', 201);

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>(longTopic);

        // then
        act.Should()
            .Throw<ArgumentException>()
            .WithMessage("*exceeds maximum length of 200*")
            .WithParameterName("messageName");
    }

    [Fact]
    public void should_accept_max_length_topic_name()
    {
        // given
        var options = _CreateBuilder();
        var maxLengthTopic = new string('a', 200);

        // when
        var result = options.WithMessageNameMapping<TestMessage>(maxLengthTopic);

        // then
        result.Should().BeSameAs(options);
    }

    [Theory]
    [InlineData("orders.café")]
    [InlineData("orders.طلب")]
    [InlineData("orders.١٢٣")]
    public void should_reject_non_ascii_letters_and_digits_in_topic_name(string messageName)
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>(messageName);

        // then
        act.Should()
            .Throw<ArgumentException>()
            .WithMessage("*invalid character*")
            .WithParameterName(nameof(messageName));
    }

    [Fact]
    public void should_validate_topic_name_characters()
    {
        // given
        var options = _CreateBuilder();

        // when/then - invalid characters
        var act1 = () => options.WithMessageNameMapping<TestMessage>("messageName@name");
        act1.Should().Throw<ArgumentException>().WithMessage("*invalid character*@*");

        var act2 = () => options.WithMessageNameMapping<TestMessage>("messageName#name");
        act2.Should().Throw<ArgumentException>().WithMessage("*invalid character*#*");

        var act3 = () => options.WithMessageNameMapping<TestMessage>("messageName name");
        act3.Should().Throw<ArgumentException>().WithMessage("*invalid character* *");

        var act4 = () => options.WithMessageNameMapping<TestMessage>("messageName/name");
        act4.Should().Throw<ArgumentException>().WithMessage("*invalid character*/*");
    }

    [Fact]
    public void should_accept_valid_topic_name_characters()
    {
        // given
        var options = _CreateBuilder();

        // when/then - valid characters: alphanumeric, dots, hyphens, underscores
        var result1 = options.WithMessageNameMapping<TestMessage>("valid.messageName-name_123");
        result1.Should().BeSameAs(options);
    }

    [Fact]
    public void should_reject_leading_dots()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>(".leading.dot");

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*cannot start or end with a dot*");
    }

    [Fact]
    public void should_reject_trailing_dots()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>("trailing.dot.");

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*cannot start or end with a dot*");
    }

    [Fact]
    public void should_reject_consecutive_dots()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>("messageName..name");

        // then
        act.Should().Throw<ArgumentException>().WithMessage("*cannot contain consecutive dots*");
    }

    [Fact]
    public void should_set_default_retry_policy()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.RetryPolicy.RetryStrategy.MaxRetryAttempts.Should().Be(2);
        options.RetryPolicy.MaxPersistedRetries.Should().Be(15);
        options.RetryPolicy.InitialDispatchGrace.Should().Be(TimeSpan.FromSeconds(30));
        options.RetryPolicy.DispatchTimeout.Should().Be(TimeSpan.FromMinutes(5));
        options.TransportPublishTimeout.Should().Be(TimeSpan.FromSeconds(10));
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.ShutdownTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.SubscriptionEstablishedTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.RetryPolicy.RetryStrategy.BackoffType.Should().Be(DelayBackoffType.Exponential);
        options.RetryPolicy.RetryStrategy.ShouldHandle.Should().NotBeNull();
    }

    [Fact]
    public void should_set_default_parallel_settings()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.EnableSubscriberParallelExecute.Should().BeFalse();
        options.SubscriberParallelExecuteThreadCount.Should().Be(Environment.ProcessorCount);
        options.SubscriberParallelExecuteBufferFactor.Should().Be(1);
        options.EnablePublishParallelSend.Should().BeFalse();
        options.ConsumerThreadCount.Should().Be(1);
    }

    [Fact]
    public void should_set_default_message_expiration()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.SucceededMessageRetention.Should().Be(TimeSpan.FromDays(1));
        options.FailedMessageRetention.Should().Be(TimeSpan.FromDays(15));
    }

    public static readonly TheoryData<TimeSpan> OutOfRangeRetentions =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(-1),
        TimeSpan.FromSeconds(int.MaxValue) + TimeSpan.FromTicks(1),
        TimeSpan.MaxValue,
    ];

    [Theory]
    [MemberData(nameof(OutOfRangeRetentions))]
    public void should_reject_message_retention_when_it_is_not_positive_or_overflows_an_expiry(TimeSpan retention)
    {
        // given
        var options = new MessagingOptions
        {
            SucceededMessageRetention = retention,
            FailedMessageRetention = retention,
        };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result
            .Errors.Select(x => x.PropertyName)
            .Should()
            .BeEquivalentTo([
                nameof(MessagingOptions.SucceededMessageRetention),
                nameof(MessagingOptions.FailedMessageRetention),
            ]);
    }

    public static readonly TheoryData<TimeSpan, bool> CleanupIntervals = new()
    {
        { TimeSpan.FromTicks(-1), false },
        { TimeSpan.Zero, true },
        { TimeSpan.FromMilliseconds(uint.MaxValue - 1), true },
        { TimeSpan.FromMilliseconds(uint.MaxValue), false },
    };

    [Theory]
    [MemberData(nameof(CleanupIntervals))]
    public void should_accept_cleanup_interval_only_when_a_timer_can_wait_it(TimeSpan interval, bool valid)
    {
        // given
        var options = new MessagingOptions { CleanupInterval = interval };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().Be(valid);
    }

    [Fact]
    public void should_reject_retry_policy_with_negative_max_persisted_retries()
    {
        // given
        var options = new RetryPolicyOptions { MaxPersistedRetries = -1 };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.MaxPersistedRetries));
    }

    [Fact]
    public void should_accept_retry_policy_with_zero_persisted_retries_and_zero_inline_retries()
    {
        // No retries at all (single attempt only) is a valid configuration.
        var options = new RetryPolicyOptions
        {
            MaxPersistedRetries = 0,
            RetryStrategy = TestRetryStrategies.ZeroDelay(0),
        };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_reject_retry_policy_with_negative_max_inline_retries()
    {
        // given
        var options = new RetryPolicyOptions { RetryStrategy = TestRetryStrategies.ZeroDelay(-1) };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == "RetryStrategy.MaxRetryAttempts");
    }

    [Fact]
    public void should_reject_retry_policy_with_max_inline_retries_above_cap()
    {
        // Cap is intentionally well above realistic production budgets but tight enough
        // to bound DoS-by-config: a custom backoff strategy returning Continue(TimeSpan.Zero)
        // combined with very high inline budget could saturate the retry-pickup index.
        var options = new RetryPolicyOptions { RetryStrategy = TestRetryStrategies.ZeroDelay(101) };

        var result = new RetryPolicyOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == "RetryStrategy.MaxRetryAttempts");
    }

    [Fact]
    public void should_reject_retry_policy_with_max_persisted_retries_above_cap()
    {
        var options = new RetryPolicyOptions { MaxPersistedRetries = 1_001 };

        var result = new RetryPolicyOptionsValidator().Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.MaxPersistedRetries));
    }

    [Fact]
    public void should_accept_retry_policy_at_max_inline_and_persisted_caps()
    {
        var options = new RetryPolicyOptions
        {
            RetryStrategy = TestRetryStrategies.ZeroDelay(100),
            MaxPersistedRetries = 1_000,
        };

        var result = new RetryPolicyOptionsValidator().Validate(options);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_reject_retry_policy_with_non_positive_initial_dispatch_grace()
    {
        // given
        var options = new RetryPolicyOptions { InitialDispatchGrace = TimeSpan.Zero };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.InitialDispatchGrace));
    }

    [Fact]
    public void should_reject_retry_policy_when_initial_dispatch_grace_exceeds_one_hour()
    {
        // given
        var options = new RetryPolicyOptions { InitialDispatchGrace = TimeSpan.FromHours(2) };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.InitialDispatchGrace));
    }

    [Fact]
    public void should_reject_retry_policy_with_invalid_dispatch_timeout()
    {
        new RetryPolicyOptionsValidator()
            .Validate(new RetryPolicyOptions { DispatchTimeout = TimeSpan.Zero })
            .IsValid.Should()
            .BeFalse();

        new RetryPolicyOptionsValidator()
            .Validate(new RetryPolicyOptions { DispatchTimeout = TimeSpan.FromHours(2) })
            .IsValid.Should()
            .BeFalse();
    }

    [Fact]
    public void should_default_the_consumer_poll_timeout_and_the_delayed_message_poll_interval_to_their_previous_values()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.ConsumerPollTimeout.Should().Be(TimeSpan.FromSeconds(1));
        options.DelayedMessagePollInterval.Should().Be(TimeSpan.FromSeconds(60));
        new MessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1_000, false)]
    [InlineData(1, true)]
    [InlineData(30_000, true)]
    [InlineData(30_001, false)]
    public void should_bound_the_consumer_poll_timeout_to_at_most_30_seconds(int milliseconds, bool valid)
    {
        // given
        var options = new MessagingOptions { ConsumerPollTimeout = TimeSpan.FromMilliseconds(milliseconds) };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().Be(valid);
        if (!valid)
        {
            result.Errors.Should().OnlyContain(x => x.PropertyName == nameof(MessagingOptions.ConsumerPollTimeout));
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1_000, false)]
    [InlineData(1, true)]
    [InlineData(120_000, true)]
    [InlineData(120_001, false)]
    public void should_bound_the_delayed_message_poll_interval_to_the_two_minute_lookahead(int milliseconds, bool valid)
    {
        // given
        var options = new MessagingOptions { DelayedMessagePollInterval = TimeSpan.FromMilliseconds(milliseconds) };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().Be(valid);
        if (!valid)
        {
            result
                .Errors.Should()
                .OnlyContain(x => x.PropertyName == nameof(MessagingOptions.DelayedMessagePollInterval));
        }
    }

    [Fact]
    public void should_leave_the_backlog_sampler_off_when_no_interval_is_set()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.BacklogSamplingInterval.Should().BeNull();
        new MessagingOptionsValidator().Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1_000, false)]
    [InlineData(0, false)]
    [InlineData(999, false)]
    [InlineData(1_000, true)]
    [InlineData(3_600_000, true)]
    public void should_require_a_backlog_sampling_interval_of_at_least_one_second_when_set(int milliseconds, bool valid)
    {
        // given
        var options = new MessagingOptions { BacklogSamplingInterval = TimeSpan.FromMilliseconds(milliseconds) };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().Be(valid);
        if (!valid)
        {
            result.Errors.Should().OnlyContain(x => x.PropertyName == nameof(MessagingOptions.BacklogSamplingInterval));
        }
    }

    [Fact]
    public void should_reject_messaging_options_with_invalid_transport_or_command_timeout()
    {
        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { TransportPublishTimeout = TimeSpan.Zero })
            .IsValid.Should()
            .BeFalse();

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { ShutdownTimeout = TimeSpan.Zero })
            .IsValid.Should()
            .BeFalse();

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { ShutdownTimeout = TimeSpan.FromMinutes(6) })
            .IsValid.Should()
            .BeFalse();

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { CommandTimeout = TimeSpan.FromMinutes(6) })
            .IsValid.Should()
            .BeFalse();

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { SubscriptionEstablishedTimeout = TimeSpan.Zero })
            .IsValid.Should()
            .BeFalse();

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { SubscriptionEstablishedTimeout = TimeSpan.FromMinutes(6) })
            .IsValid.Should()
            .BeFalse();
    }

    [Fact]
    public void should_reject_messaging_options_with_non_positive_dead_node_reconcile_interval()
    {
        var zero = new MessagingOptionsValidator().Validate(
            new MessagingOptions { DeadNodeReconcileInterval = TimeSpan.Zero }
        );
        zero.IsValid.Should().BeFalse();
        zero.Errors.Should().Contain(x => x.PropertyName == nameof(MessagingOptions.DeadNodeReconcileInterval));

        new MessagingOptionsValidator()
            .Validate(new MessagingOptions { DeadNodeReconcileInterval = TimeSpan.FromSeconds(-1) })
            .IsValid.Should()
            .BeFalse();
    }

    [Fact]
    public void should_accept_messaging_options_with_unset_dead_node_reconcile_interval()
    {
        var result = new MessagingOptionsValidator().Validate(
            new MessagingOptions { DeadNodeReconcileInterval = null }
        );

        result.Errors.Should().NotContain(x => x.PropertyName == nameof(MessagingOptions.DeadNodeReconcileInterval));
    }

    [Fact]
    public void should_reject_messaging_options_with_non_positive_scheduler_batch_size()
    {
        var result = new MessagingOptionsValidator().Validate(new MessagingOptions { SchedulerBatchSize = 0 });

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(MessagingOptions.SchedulerBatchSize));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1025, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1025, 1)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 1025)]
    [InlineData(1, 1000, 101)]
    public void should_reject_unbounded_messaging_concurrency(
        int consumerThreads,
        int subscriberThreads,
        int bufferFactor
    )
    {
        var result = new MessagingOptionsValidator().Validate(
            new MessagingOptions
            {
                ConsumerThreadCount = consumerThreads,
                SubscriberParallelExecuteThreadCount = subscriberThreads,
                SubscriberParallelExecuteBufferFactor = bufferFactor,
            }
        );

        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(100001, 200)]
    [InlineData(1000, 0)]
    [InlineData(1000, 100001)]
    public void should_reject_unbounded_scheduler_and_retry_batches(int schedulerBatchSize, int retryBatchSize)
    {
        var result = new MessagingOptionsValidator().Validate(
            new MessagingOptions { SchedulerBatchSize = schedulerBatchSize, RetryBatchSize = retryBatchSize }
        );

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_reject_retry_policy_with_non_positive_on_terminal_timeout()
    {
        // given
        var options = new RetryPolicyOptions { OnTerminalTimeout = TimeSpan.Zero };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.OnTerminalTimeout));
    }

    [Fact]
    public void should_reject_retry_policy_when_on_terminal_timeout_exceeds_one_hour()
    {
        // given
        var options = new RetryPolicyOptions { OnTerminalTimeout = TimeSpan.FromHours(2) };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.OnTerminalTimeout));
    }

    [Fact]
    public void should_reject_retry_policy_with_null_retry_strategy()
    {
        // given
        var options = new RetryPolicyOptions { RetryStrategy = null! };

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(x => x.PropertyName == nameof(RetryPolicyOptions.RetryStrategy));
    }

    [Fact]
    public void should_accept_default_retry_policy()
    {
        // given
        var options = new RetryPolicyOptions();

        // when
        var result = new RetryPolicyOptionsValidator().Validate(options);

        // then
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_require_transactional_inbox_capability_by_default()
    {
        new MessagingOptions().MinimumInboxGuarantee.Should().Be(InboxGuarantee.Transactional);
    }

    [Fact]
    public void should_reject_unknown_required_inbox_capability()
    {
        var result = new MessagingOptionsValidator().Validate(
            new MessagingOptions { MinimumInboxGuarantee = (InboxGuarantee)999 }
        );

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(error => error.PropertyName == nameof(MessagingOptions.MinimumInboxGuarantee));
    }

    [Theory]
    [InlineData(null, "v1", "consumer identity")]
    [InlineData("orders-projection", null, "contract version")]
    public void should_reject_durable_metadata_without_explicit_identity_or_contract_version(
        string? consumerIdentity,
        string? contractVersion,
        string expectedMessage
    )
    {
        var options = new MessagingOptions();

        var act = () =>
            options.CreateConsumerMetadata(
                typeof(TestConsumer),
                typeof(TestMessage),
                mappedMessageName: "orders.created",
                consumerIdentity: consumerIdentity!,
                messageContractVersion: contractVersion!,
                lane: MessageLane.Bus
            );

        act.Should().Throw<MessagingConfigurationException>().WithMessage($"*{expectedMessage}*");
    }

    [Fact]
    public void should_reject_duplicate_topic_mapping_with_different_topic()
    {
        // given
        var services = new ServiceCollection().AddOptions();
        var options = new MessagingSetupBuilder(services, new MessagingOptions());
        options.WithMessageNameMapping<TestMessage>("first.messageName");
        options.WithMessageNameMapping<TestMessage>("second.messageName");
        using var provider = services.BuildServiceProvider();

        // when - the mappings are recorded, and the registry build folds them
        var act = () => SetupMessaging.BuildConsumerRegistry(provider);

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*already mapped to messageName*first.messageName*Cannot map to*second.messageName*");
    }

    [Fact]
    public void should_allow_same_topic_mapping()
    {
        // given
        var options = _CreateBuilder();
        options.WithMessageNameMapping<TestMessage>("same.messageName");

        // when
        var result = options.WithMessageNameMapping<TestMessage>("same.messageName");

        // then - should not throw
        result.Should().BeSameAs(options);
    }

    [Fact]
    public void should_reject_null_topic()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>(null!);

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_empty_topic()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>("");

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_whitespace_topic()
    {
        // given
        var options = _CreateBuilder();

        // when
        var act = () => options.WithMessageNameMapping<TestMessage>("   ");

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_set_default_scheduler_batch_size()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.SchedulerBatchSize.Should().Be(1000);
    }

    [Fact]
    public void should_set_default_cleanup_interval()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.CleanupInterval.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void should_have_default_json_serializer_options()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.JsonSerializerOptions.Should().NotBeNull();
    }

    [Fact]
    public void should_have_storage_lock_disabled_by_default()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.UseStorageLock.Should().BeFalse();
    }

    [Fact]
    public void should_have_null_publish_batch_size_by_default()
    {
        // given
        var options = new MessagingOptions();

        // then
        options.PublishBatchSize.Should().BeNull();
    }

    private static MessagingSetupBuilder _CreateBuilder()
    {
        var services = new ServiceCollection();
        var options = new MessagingOptions();
        return new MessagingSetupBuilder(services, options);
    }

    private sealed class TestMessage;

    private sealed class TestConsumer : IConsume<TestMessage>
    {
        public ValueTask ConsumeAsync(ConsumeContext<TestMessage> context, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void should_accept_default_dispatch_timeout_against_the_inline_publish_burst()
    {
        var result = new MessagingOptionsValidator().Validate(new MessagingOptions());

        result
            .Errors.Should()
            .NotContain(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal));
    }

    [Fact]
    [Guarantee("MSG-REG-01")]
    public void should_reject_dispatch_timeout_shorter_than_the_inline_publish_burst()
    {
        // given — three attempts of up to 2 minutes each plus 1 s and 2 s of exponential backoff take 6:03
        var options = new MessagingOptions
        {
            TransportPublishTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy =
            {
                DispatchTimeout = TimeSpan.FromMinutes(5),
                RetryStrategy = new()
                {
                    MaxRetryAttempts = 2,
                    Delay = TimeSpan.FromSeconds(1),
                    BackoffType = DelayBackoffType.Exponential,
                    MaxDelay = TimeSpan.FromMinutes(5),
                },
            },
        };

        // when
        var result = new MessagingOptionsValidator().Validate(options);

        // then
        result
            .Errors.Should()
            .ContainSingle(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal))
            .Which.ErrorMessage.Should()
            .Contain("DispatchTimeout (00:05:00)")
            .And.Contain("(00:06:03)")
            .And.Contain("TransportPublishTimeout (00:02:00)");
    }

    [Theory]
    // Exponential 10 s capped at 15 s: 10 + 15 + 15 + 15 = 55 s of delay, plus 5 × 1 s of publishing.
    [InlineData(DelayBackoffType.Exponential, 10, 4, 15, 1, 60)]
    // Linear 10 s capped at 25 s: 10 + 20 + 25 = 55 s of delay, plus 4 × 5 s of publishing.
    [InlineData(DelayBackoffType.Linear, 10, 3, 25, 5, 75)]
    // Constant 10 s capped at 4 s: 3 × 4 s of delay, plus 4 × 2 s of publishing.
    [InlineData(DelayBackoffType.Constant, 10, 3, 4, 2, 20)]
    // No retries: one attempt and no delay.
    [InlineData(DelayBackoffType.Exponential, 10, 0, 15, 7, 7)]
    public void should_require_dispatch_timeout_to_exceed_the_capped_nominal_burst(
        DelayBackoffType backoffType,
        int delaySeconds,
        int maxRetryAttempts,
        int maxDelaySeconds,
        int publishTimeoutSeconds,
        int expectedBurstSeconds
    )
    {
        MessagingOptions create(TimeSpan dispatchTimeout) =>
            new()
            {
                TransportPublishTimeout = TimeSpan.FromSeconds(publishTimeoutSeconds),
                RetryPolicy =
                {
                    DispatchTimeout = dispatchTimeout,
                    RetryStrategy = new()
                    {
                        MaxRetryAttempts = maxRetryAttempts,
                        Delay = TimeSpan.FromSeconds(delaySeconds),
                        BackoffType = backoffType,
                        MaxDelay = TimeSpan.FromSeconds(maxDelaySeconds),
                    },
                },
            };
        var burst = TimeSpan.FromSeconds(expectedBurstSeconds);
        var validator = new MessagingOptionsValidator();

        // A lease exactly as long as the burst can still lapse before the last attempt's write, so it must exceed it.
        validator
            .Validate(create(burst))
            .Errors.Should()
            .Contain(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal));
        validator
            .Validate(create(burst + TimeSpan.FromTicks(1)))
            .Errors.Should()
            .NotContain(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal));
    }

    [Fact]
    public void should_saturate_the_inline_publish_burst_instead_of_overflowing()
    {
        // given — an out-of-range retry count with uncapped exponential backoff, which its own rule also rejects
        var options = new MessagingOptions
        {
            RetryPolicy =
            {
                RetryStrategy = new()
                {
                    MaxRetryAttempts = int.MaxValue,
                    Delay = TimeSpan.FromSeconds(1),
                    BackoffType = DelayBackoffType.Exponential,
                    MaxDelay = null,
                },
            },
        };

        // when
        var act = () => new MessagingOptionsValidator().Validate(options);

        // then
        act.Should()
            .NotThrow()
            .Which.Errors.Should()
            .Contain(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal));
    }

    [Fact]
    public void should_skip_the_inline_publish_burst_rule_when_retry_strategy_is_null()
    {
        var options = new MessagingOptions { RetryPolicy = { RetryStrategy = null! } };

        var result = new MessagingOptionsValidator().Validate(options);

        result.Errors.Should().Contain(e => e.ErrorMessage == "RetryStrategy must not be null.");
        result
            .Errors.Should()
            .NotContain(e => e.ErrorMessage.Contains("inline publish burst", StringComparison.Ordinal));
    }
}
