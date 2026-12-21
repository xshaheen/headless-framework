// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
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
        var prepared = factory.Create(new SampleEvent("a"));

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
        var prepared = factory.Create(new SampleEvent("a"), options);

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
        var prepared = factory.Create(new SampleEvent("a"), options, lane: MessageLane.Queue);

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
        var prepared = factory.Create(new SampleEvent("a"), options);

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
        var ambientPrepared = factory.Create(new SampleEvent("ambient"));
        var explicitPrepared = factory.Create(
            new SampleEvent("explicit"),
            new PublishOptions { Culture = "de-DE", UICulture = "es-ES" }
        );
        var uiOnlyPrepared = factory.Create(new SampleEvent("ui-only"), new PublishOptions { UICulture = "ar-EG" });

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
                new SampleEvent("s"),
                new PublishOptions { SuppressAmbientBusinessContext = true }
            );
            systemMessage = factory.Create(new SampleEvent("sys"), new PublishOptions { IsSystemMessage = true });
        }

        PreparedPublishMessage invariant;
        using (CultureHelper.Use(CultureInfo.InvariantCulture, CultureInfo.InvariantCulture))
        {
            invariant = factory.Create(new SampleEvent("inv"));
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
        var act = () => factory.Create(new SampleEvent("a"), options);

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
        var actCulture = () => factory.Create(new SampleEvent("a"), new PublishOptions { Culture = invalidTag });
        var actUICulture = () => factory.Create(new SampleEvent("a"), new PublishOptions { UICulture = invalidTag });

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
        var act = () => factory.Create(new SampleEvent("a"), new PublishOptions { Culture = tooLong });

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
            MethodName = "ConsumeAsync",
            MessageType = typeof(SampleEvent),
            MessageBinding = ConsumeMessageBinding.For<SampleEvent>(),
            Lane = MessageLane.Bus,
            Dispatch = (_, ctx, _) =>
            {
                observedCulture = CultureInfo.CurrentCulture.Name;
                observedUICulture = CultureInfo.CurrentUICulture.Name;
                contextCulture = ctx.Culture;
                contextUICulture = ctx.UICulture;
                return ValueTask.CompletedTask;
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
            MethodName = "ConsumeAsync",
            MessageType = typeof(SampleEvent),
            MessageBinding = ConsumeMessageBinding.For<SampleEvent>(),
            Lane = MessageLane.Bus,
            Dispatch = (_, ctx, _) =>
            {
                observedCulture = CultureInfo.CurrentCulture.Name;
                observedUICulture = CultureInfo.CurrentUICulture.Name;
                contextCulture = ctx.Culture;
                contextUICulture = ctx.UICulture;
                return ValueTask.CompletedTask;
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

    private sealed record SampleEvent(string Value);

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
