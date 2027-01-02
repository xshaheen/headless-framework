// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests.Culture;

public sealed class MessagingCulturePropagationTests : TestBase
{
    [Fact]
    public void should_capture_ambient_culture_and_ui_culture_by_default()
    {
        // given
        var factory = _CreateFactory();

        // when
        using var _ = CultureHelper.Use("fr-FR", "ar-EG");
        var prepared = factory.Create(SampleEvent.Topic, new SampleEvent("a"));

        // then
        Headers.Culture.Should().Be("headless-culture");
        Headers.UICulture.Should().Be("headless-ui-culture");
        prepared.Message.Headers[Headers.Culture].Should().Be("fr-FR");
        prepared.Message.Headers[Headers.UICulture].Should().Be("ar-EG");
    }

    [Fact]
    public void should_set_both_headers_when_only_explicit_culture_is_supplied()
    {
        // given
        var factory = _CreateFactory();
        var options = new PublishOptionsBuilder().WithCulture("de-DE").Build();

        // when
        using var _ = CultureHelper.Use("fr-FR", "ar-EG");
        var prepared = factory.Create(SampleEvent.Topic, new SampleEvent("a"), options);

        // then
        prepared.Message.Headers[Headers.Culture].Should().Be("de-DE");
        prepared.Message.Headers[Headers.UICulture].Should().Be("de-DE");
    }

    [Fact]
    public void should_set_split_headers_when_both_explicit_culture_and_ui_culture_are_supplied()
    {
        // given
        var factory = _CreateFactory();
        var options = new QueueOptionsBuilder().WithCulture("en-us", "ar-eg").Build();

        // when
        using var _ = CultureHelper.Use("fr-FR", "fr-FR");
        var prepared = factory.Create(SampleEvent.Topic, new SampleEvent("a"), options, lane: MessageLane.Queue);

        // then — normalized BCP-47 tags
        prepared.Message.Headers[Headers.Culture].Should().Be("en-US");
        prepared.Message.Headers[Headers.UICulture].Should().Be("ar-EG");
    }

    [Fact]
    public void should_keep_ambient_formatting_culture_when_only_explicit_ui_culture_is_supplied()
    {
        // given
        var factory = _CreateFactory();
        var options = new PublishOptions { UICulture = "ar-EG" };

        // when
        using var _ = CultureHelper.Use("fr-FR", "en-US");
        var prepared = factory.Create(SampleEvent.Topic, new SampleEvent("a"), options);

        // then
        prepared.Message.Headers[Headers.Culture].Should().Be("fr-FR");
        prepared.Message.Headers[Headers.UICulture].Should().Be("ar-EG");
    }

    [Fact]
    public void should_skip_ambient_capture_when_propagate_culture_is_disabled_but_honor_explicit_overrides()
    {
        // given
        var factory = _CreateFactory(new MessagingOptions { PropagateCulture = false });

        // when
        using var _ = CultureHelper.Use("fr-FR", "ar-EG");
        var ambientPrepared = factory.Create(SampleEvent.Topic, new SampleEvent("ambient"));
        var explicitPrepared = factory.Create(
            SampleEvent.Topic,
            new SampleEvent("explicit"),
            new PublishOptions { Culture = "de-DE", UICulture = "es-ES" }
        );
        var uiOnlyPrepared = factory.Create(
            SampleEvent.Topic,
            new SampleEvent("ui-only"),
            new PublishOptions { UICulture = "ar-EG" }
        );

        // then
        ambientPrepared.Message.Headers.Should().NotContainKey(Headers.Culture);
        ambientPrepared.Message.Headers.Should().NotContainKey(Headers.UICulture);

        explicitPrepared.Message.Headers[Headers.Culture].Should().Be("de-DE");
        explicitPrepared.Message.Headers[Headers.UICulture].Should().Be("es-ES");

        uiOnlyPrepared.Message.Headers.Should().NotContainKey(Headers.Culture);
        uiOnlyPrepared.Message.Headers[Headers.UICulture].Should().Be("ar-EG");
    }

    [Fact]
    public void should_skip_ambient_capture_for_suppressed_business_context_system_messages_and_invariant_culture()
    {
        // given
        var factory = _CreateFactory();

        // when
        PreparedPublishMessage suppressed;
        PreparedPublishMessage systemMessage;
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            suppressed = factory.Create(
                SampleEvent.Topic,
                new SampleEvent("s"),
                new PublishOptions { SuppressAmbientBusinessContext = true }
            );
            systemMessage = factory.Create(
                SampleEvent.Topic,
                new SampleEvent("sys"),
                new PublishOptions { IsSystemMessage = true }
            );
        }

        PreparedPublishMessage invariant;
        using (CultureHelper.Use(CultureInfo.InvariantCulture, CultureInfo.InvariantCulture))
        {
            invariant = factory.Create(SampleEvent.Topic, new SampleEvent("inv"));
        }

        // then
        suppressed.Message.Headers.Should().NotContainKey(Headers.Culture);
        suppressed.Message.Headers.Should().NotContainKey(Headers.UICulture);
        systemMessage.Message.Headers.Should().NotContainKey(Headers.Culture);
        systemMessage.Message.Headers.Should().NotContainKey(Headers.UICulture);
        invariant.Message.Headers.Should().NotContainKey(Headers.Culture);
        invariant.Message.Headers.Should().NotContainKey(Headers.UICulture);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_capture_ambient_culture_for_a_system_message_that_keeps_it_only_when_propagation_is_on(
        bool propagate
    )
    {
        // given
        var factory = _CreateFactory(new MessagingOptions { PropagateCulture = propagate });
        var options = new PublishOptions { IsSystemMessage = true, KeepsAmbientCulture = true };

        // when
        using var _ = CultureHelper.Use("fr-FR", "ar-EG");
        var headers = factory.Create(SampleEvent.Topic, new SampleEvent("a"), options).Message.Headers;

        // then
        headers.TryGetValue(Headers.Culture, out var culture);
        headers.TryGetValue(Headers.UICulture, out var uiCulture);
        culture.Should().Be(propagate ? "fr-FR" : null);
        uiCulture.Should().Be(propagate ? "ar-EG" : null);
    }

    [Theory]
    [InlineData("headless-culture")]
    [InlineData("headless-ui-culture")]
    public void should_reject_raw_custom_culture_headers(string header)
    {
        // given
        var factory = _CreateFactory();
        var options = new PublishOptions
        {
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [header] = "en-US" },
        };

        // when
        var act = () => factory.Create(SampleEvent.Topic, new SampleEvent("a"), options);

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{header}*reserved*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-real-culture-xyz")]
    [InlineData(" en-US")]
    [InlineData("en-US\r\nX-Injected: 1")]
    public void should_reject_invalid_explicit_culture_tags_at_publish_time(string invalidTag)
    {
        // given
        var factory = _CreateFactory();

        // when
        var actCulture = () =>
            factory.Create(SampleEvent.Topic, new SampleEvent("a"), new PublishOptions { Culture = invalidTag });
        var actUICulture = () =>
            factory.Create(SampleEvent.Topic, new SampleEvent("a"), new PublishOptions { UICulture = invalidTag });

        // then
        actCulture.Should().Throw<ArgumentException>().WithParameterName("Culture");
        actUICulture.Should().Throw<ArgumentException>().WithParameterName("UICulture");
    }

    [Fact]
    public void should_reject_overlength_explicit_culture_tag_at_publish_time()
    {
        // given
        var factory = _CreateFactory();
        var tooLong = new string('a', MessageOptions.CultureMaxLength + 1);

        // when
        var act = () =>
            factory.Create(SampleEvent.Topic, new SampleEvent("a"), new PublishOptions { Culture = tooLong });

        // then
        act.Should().Throw<ArgumentException>().WithParameterName("Culture");
    }

    [Fact]
    public async Task should_restore_culture_in_consume_middleware_pipeline_and_expose_on_consume_context()
    {
        // given
        string? observedCulture = null;
        string? observedUICulture = null;
        string? contextCulture = null;
        string? contextUICulture = null;

        var services = new ServiceCollection().BuildServiceProvider();
        var pipeline = new ConsumeMiddlewarePipeline(services, Substitute.For<IRuntimeConsumerRegistry>());
        var descriptor = new ConsumerExecutorDescriptor
        {
            MessageName = "sample.event",
            SubscriptionName = "sample.sub",
            ConsumerType = typeof(MessagingCulturePropagationTests),
            MethodName = "HandleAsync",
            MessageType = typeof(SampleEvent),
            MessageBinding = ConsumeMessageBinding.For<SampleEvent>(),
            Lane = MessageLane.Bus,
            Dispatch = (_, ctx, _) =>
            {
                observedCulture = CultureInfo.CurrentCulture.Name;
                observedUICulture = CultureInfo.CurrentUICulture.Name;
                contextCulture = ctx.Culture;
                contextUICulture = ctx.UICulture;
                return ValueTask.FromResult(Result.Success);
            },
        };

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "sample.event",
            [Headers.Culture] = "fr-FR",
            [Headers.UICulture] = "ar-EG",
        };
        var medium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, new SampleEvent("a")),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero),
        };

        // when
        using (CultureHelper.Use("en-US", "en-US"))
        {
            await pipeline.ExecuteInScopeAsync(
                new ConsumerContext(descriptor, medium),
                new SampleEvent("a"),
                services,
                AbortToken
            );

            // outer culture is restored after pipeline completes
            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
        }

        // then
        observedCulture.Should().Be("fr-FR");
        observedUICulture.Should().Be("ar-EG");
        contextCulture.Should().Be("fr-FR");
        contextUICulture.Should().Be("ar-EG");
    }

    [Fact]
    public async Task should_leave_host_default_unchanged_and_warn_when_wire_culture_headers_are_invalid()
    {
        // given
        string? observedCulture = null;
        string? observedUICulture = null;
        string? contextCulture = null;
        string? contextUICulture = null;
        var logger = new RecordingLogger<ConsumeMiddlewarePipeline>();

        var services = new ServiceCollection().BuildServiceProvider();
        var pipeline = new ConsumeMiddlewarePipeline(
            services,
            Substitute.For<IRuntimeConsumerRegistry>(),
            logger: logger
        );
        var descriptor = new ConsumerExecutorDescriptor
        {
            MessageName = "sample.event",
            SubscriptionName = "sample.sub",
            ConsumerType = typeof(MessagingCulturePropagationTests),
            MethodName = "HandleAsync",
            MessageType = typeof(SampleEvent),
            MessageBinding = ConsumeMessageBinding.For<SampleEvent>(),
            Lane = MessageLane.Bus,
            Dispatch = (_, ctx, _) =>
            {
                observedCulture = CultureInfo.CurrentCulture.Name;
                observedUICulture = CultureInfo.CurrentUICulture.Name;
                contextCulture = ctx.Culture;
                contextUICulture = ctx.UICulture;
                return ValueTask.FromResult(Result.Success);
            },
        };

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "sample.event",
            [Headers.Culture] = "not-a-valid-culture-xyz",
            [Headers.UICulture] = new string('x', MessageOptions.CultureMaxLength + 5),
        };
        var medium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, new SampleEvent("a")),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero),
        };

        // when
        using (CultureHelper.Use("en-US", "en-GB"))
        {
            await pipeline.ExecuteInScopeAsync(
                new ConsumerContext(descriptor, medium),
                new SampleEvent("a"),
                services,
                AbortToken
            );
        }

        // then
        observedCulture.Should().Be("en-US");
        observedUICulture.Should().Be("en-GB");
        contextCulture.Should().BeNull();
        contextUICulture.Should().BeNull();
        logger.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_restore_culture_inside_on_terminal_callback()
    {
        // given
        string? observedCulture = null;
        string? observedUICulture = null;
        var policy = new RetryPolicyOptions
        {
            OnTerminal = (_, _) =>
            {
                observedCulture = CultureInfo.CurrentCulture.Name;
                observedUICulture = CultureInfo.CurrentUICulture.Name;
                return Task.CompletedTask;
            },
        };
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "sample.event",
            [Headers.Culture] = "de-DE",
            [Headers.UICulture] = "ar-EG",
        };
        var message = new Message(headers, new SampleEvent("a"));
        var services = new ServiceCollection().BuildServiceProvider();

        // when
        using (CultureHelper.Use("en-US", "en-US"))
        {
            await RetryHelper.RunOnTerminalAsync(
                policy,
                message,
                MessageLane.Bus,
                Guid.NewGuid(),
                retryCount: 1,
                exception: new InvalidOperationException("boom"),
                services,
                MessageType.Subscribe,
                MessageTerminalReason.RetriesExhausted,
                NullLogger.Instance,
                TimeProvider.System,
                CancellationToken.None
            );

            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-US");
        }

        // then
        observedCulture.Should().Be("de-DE");
        observedUICulture.Should().Be("ar-EG");
    }

    [Fact]
    public void should_round_trip_regional_icu_cultures_ar_001_and_en_ae()
    {
        var factory = _CreateFactory();

        // Ambient ar-001 / en-AE capture and resolve cleanly.
        Message ambientMessage;
        using (CultureHelper.Use("ar-001", "en-AE"))
        {
            ambientMessage = factory.Create(SampleEvent.Topic, new SampleEvent("a")).Message;
        }

        ambientMessage.Headers[Headers.Culture].Should().Be("ar-001");
        ambientMessage.Headers[Headers.UICulture].Should().Be("en-AE");

        var logger = new RecordingLogger<MessagingCulturePropagationTests>();
        var resolved = CultureContextScope.Resolve(ambientMessage.Headers, logger);
        resolved.CultureName.Should().Be("ar-001");
        resolved.UICultureName.Should().Be("en-AE");
        logger.Warnings.Should().BeEmpty();

        // Explicit ar-001 / en-AE overrides validate and stamp cleanly.
        var explicitMessage = factory
            .Create(
                SampleEvent.Topic,
                new SampleEvent("b"),
                new PublishOptions { Culture = "ar-001", UICulture = "en-AE" }
            )
            .Message;
        explicitMessage.Headers[Headers.Culture].Should().Be("ar-001");
        explicitMessage.Headers[Headers.UICulture].Should().Be("en-AE");
    }

    [Fact]
    public void should_reject_und_on_publish_and_ignore_inbound_und_headers_without_breaking_consume_or_batches()
    {
        var factory = _CreateFactory();

        // Explicit "und" fails strict publish validation in both slots.
        var actCulture = () =>
            factory.Create(SampleEvent.Topic, new SampleEvent("a"), new PublishOptions { Culture = "und" });
        var actUi = () =>
            factory.Create(
                SampleEvent.Topic,
                new SampleEvent("a"),
                new PublishOptions { Culture = "en-US", UICulture = "und" }
            );
        actCulture.Should().Throw<ArgumentException>();
        actUi.Should().Throw<ArgumentException>();

        // Inbound "und" headers warn and produce null context culture rather than throwing during binding/batch creation.
        var logger = new RecordingLogger<MessagingCulturePropagationTests>();
        var binding = ConsumeMessageBinding<SampleEvent>.Instance;

        var malformedHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "sample.event",
            [Headers.Culture] = "und",
            [Headers.UICulture] = "und",
        };
        var malformedMedium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Lane = MessageLane.Bus,
            Origin = new Message(malformedHeaders, new SampleEvent("bad")),
            Content = "{}",
            Added = new DateTimeOffset(2026, 7, 26, 13, 0, 0, TimeSpan.Zero),
        };
        var malformedResolved = CultureContextScope.Resolve(malformedHeaders, logger);
        malformedResolved.CultureName.Should().BeNull();
        malformedResolved.UICultureName.Should().BeNull();
        logger.Warnings.Should().HaveCount(2);

        var validHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString("D"),
            [Headers.MessageName] = "sample.event",
            [Headers.Culture] = "en-AE",
            [Headers.UICulture] = "ar-001",
        };
        var validMedium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Lane = MessageLane.Bus,
            Origin = new Message(validHeaders, new SampleEvent("ok")),
            Content = "{}",
            Added = new DateTimeOffset(2026, 7, 26, 13, 0, 0, TimeSpan.Zero),
        };
        var validResolved = CultureContextScope.Resolve(validHeaders, logger);

        var ctx1 = binding.CreateContext(
            new SampleEvent("bad"),
            malformedMedium,
            new MessageHeader(malformedHeaders),
            tenantId: null,
            MessageLane.Bus,
            malformedResolved
        );
        var ctx2 = binding.CreateContext(
            new SampleEvent("ok"),
            validMedium,
            new MessageHeader(validHeaders),
            tenantId: null,
            MessageLane.Bus,
            validResolved
        );
        var batch = (ConsumeBatchContext<SampleEvent>)binding.CreateBatchContext([ctx1, ctx2], tenantId: null);

        ctx1.Culture.Should().BeNull();
        ctx1.UICulture.Should().BeNull();
        ctx2.Culture.Should().Be("en-AE");
        ctx2.UICulture.Should().Be("ar-001");
        batch.Messages.Should().HaveCount(2);
    }

    private static MessagePublishRequestFactory _CreateFactory(MessagingOptions? options = null)
    {
        var registry = Substitute.For<IConsumerRegistry>();
        registry
            .TryGetRawMessageName(typeof(SampleEvent), Arg.Any<MessageLane>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                call[2] = "sample.event";
                return true;
            });

        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new MessagePublishRequestFactory(
            guidGenerator,
            TimeProvider.System,
            Options.Create(options ?? new MessagingOptions()),
            registry,
            Substitute.For<ICurrentTenant>()
        );
    }

    private sealed record SampleEvent(string Value)
    {
        public static readonly SignalTopic<SampleEvent> Topic = new("SampleEvent");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
