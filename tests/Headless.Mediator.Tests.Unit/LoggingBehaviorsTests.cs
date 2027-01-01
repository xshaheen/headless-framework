// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Logging;
using Headless.Mediator;
using Headless.Mediator.Behaviors;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed class LoggingBehaviorsTests : TestBase
{
    private static readonly IServiceProvider _Services = new ServiceCollection()
        .AddSingleton<ICurrentUser, NullCurrentUser>()
        .BuildServiceProvider();

    private static readonly MediatorPayloadLogging _PayloadsOff = new(Enabled: false);
    private static readonly MediatorPayloadLogging _PayloadsOn = new(Enabled: true);

    [Fact]
    public async Task should_invoke_next_from_request_logging_behavior()
    {
        // given
        var response = new TestResponse();
        var behavior = new RequestLoggingBehavior(NullLogger<RequestLoggingBehavior>.Instance, _PayloadsOff);
        var callCount = 0;

        // when
        var result = await behavior.InvokeAsync(
            new TestRequest(),
            _CreateNext(response, () => callCount++),
            AbortToken
        );

        // then
        result.GetValueOrThrow().Should().BeSameAs(response);
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task should_invoke_next_from_response_logging_behavior()
    {
        // given
        var response = new TestResponse();
        var behavior = new ResponseLoggingBehavior(NullLogger<ResponseLoggingBehavior>.Instance, _PayloadsOff);
        var callCount = 0;

        // when
        var result = await behavior.InvokeAsync(
            new TestRequest(),
            _CreateNext(response, () => callCount++),
            AbortToken
        );

        // then
        result.GetValueOrThrow().Should().BeSameAs(response);
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task should_invoke_next_from_critical_request_logging_behavior()
    {
        // given
        var response = new TestResponse();
        var behavior = new CriticalRequestLoggingBehavior(
            NullLogger<CriticalRequestLoggingBehavior>.Instance,
            _PayloadsOff
        );
        var callCount = 0;

        // when
        var result = await behavior.InvokeAsync(
            new TestRequest(),
            _CreateNext(response, () => callCount++),
            AbortToken
        );

        // then
        result.GetValueOrThrow().Should().BeSameAs(response);
        callCount.Should().Be(1);
    }

    [Fact]
    public void should_throw_argument_null_exception_when_logging_behavior_dependencies_are_null()
    {
        // when
        var loggerAction = () => new RequestLoggingBehavior(logger: null!, _PayloadsOff);
        var payloadsAction = () =>
            new RequestLoggingBehavior(NullLogger<RequestLoggingBehavior>.Instance, payloadLogging: null!);

        // then
        loggerAction.Should().ThrowExactly<ArgumentNullException>().WithParameterName("logger");
        payloadsAction.Should().ThrowExactly<ArgumentNullException>().WithParameterName("payloadLogging");
    }

    [Theory]
    [InlineData(false, "[Mediator:Message] (null) TestRequest")]
    [InlineData(true, "[Mediator:Message] user-7 TestRequest")]
    public async Task should_log_the_user_of_the_scope_when_the_host_registers_one(bool hasUser, string expected)
    {
        // given
        var logger = new CapturingLogger<RequestLoggingBehavior>();
        var behavior = new RequestLoggingBehavior(logger, _PayloadsOff);
        var services = new ServiceCollection();

        if (hasUser)
        {
            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(new UserId("user-7"));
            services.AddScoped(_ => user);
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        // when
        _ = await behavior.InvokeAsync(
            new TestRequest(),
            new RequestNext<TestRequest, Result<TestResponse>>(
                (_, _) => ValueTask.FromResult<Result<TestResponse>>(new TestResponse()),
                scope.ServiceProvider
            ),
            AbortToken
        );

        // then
        logger.Entries.Should().ContainSingle().Which.Message.Should().Be(expected);
    }

    [Fact]
    public async Task should_not_log_payload_at_warning_from_critical_request_logging_behavior()
    {
        // given
        var logger = new CapturingLogger<CriticalRequestLoggingBehavior>();
        var behavior = new CriticalRequestLoggingBehavior(logger, _PayloadsOn);
        var response = new TestResponse();

        // when
        var result = await behavior.InvokeAsync(
            new SensitiveRequest(Password: "hunter2"),
            new RequestNext<SensitiveRequest, Result<TestResponse>>(
                async (_, cancellationToken) =>
                {
                    // real-wait: the slow-request threshold is measured with Stopwatch.GetTimestamp, which no test clock can move
                    await Task.Delay(TimeSpan.FromSeconds(1.1), cancellationToken);

                    return response;
                },
                _Services
            ),
            AbortToken
        );

        // then: the Warning alert carries type names only; payloads are Debug-only, and elapsed time has no bogus "ms" suffix
        result.GetValueOrThrow().Should().BeSameAs(response);
        var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(nameof(SensitiveRequest));
        warning.Message.Should().NotContain("hunter2");
        warning.Message.Should().NotContain("ms ");

        var debug = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Debug).Subject;
        debug.Message.Should().Contain("hunter2");
    }

    [Fact]
    public async Task should_log_no_payload_from_slow_request_behavior_when_payloads_are_off()
    {
        // given
        var logger = new CapturingLogger<CriticalRequestLoggingBehavior>();
        var behavior = new CriticalRequestLoggingBehavior(logger, _PayloadsOff);

        // when
        _ = await behavior.InvokeAsync(
            new SensitiveRequest(Password: "hunter2"),
            new RequestNext<SensitiveRequest, Result<TestResponse>>(
                async (_, cancellationToken) =>
                {
                    // real-wait: the slow-request threshold is measured with Stopwatch.GetTimestamp, which no test clock can move
                    await Task.Delay(TimeSpan.FromSeconds(1.1), cancellationToken);

                    return new TestResponse();
                },
                _Services
            ),
            AbortToken
        );

        // then: the Warning alert still fires, and no entry carries the payload
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);
        logger.Entries.Should().NotContain(e => e.Message.Contains("hunter2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_log_request_payload_only_when_payloads_are_on(bool logPayloads)
    {
        // given
        var logger = new CapturingLogger<RequestLoggingBehavior>();
        var behavior = new RequestLoggingBehavior(logger, new MediatorPayloadLogging(logPayloads));

        // when
        _ = await behavior.InvokeAsync(
            new SensitiveRequest(Password: "hunter2"),
            _CreateNext<SensitiveRequest>(),
            AbortToken
        );

        // then: the entry always names the message, and carries its content only when asked
        var entry = logger.Entries.Should().ContainSingle(e => e.EventId.Id == 1).Subject;
        entry.Message.Should().Contain(nameof(SensitiveRequest));
        entry.Message.Contains("hunter2", StringComparison.Ordinal).Should().Be(logPayloads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_log_response_payload_only_when_payloads_are_on(bool logPayloads)
    {
        // given
        var logger = new CapturingLogger<ResponseLoggingBehavior>();
        var behavior = new ResponseLoggingBehavior(logger, new MediatorPayloadLogging(logPayloads));

        // when
        _ = await behavior.InvokeAsync(
            new SensitiveRequest(Password: "hunter2"),
            _CreateNext<SensitiveRequest>(),
            AbortToken
        );

        // then
        var entry = logger.Entries.Should().ContainSingle(e => e.EventId.Id == 2).Subject;
        entry.Message.Should().Contain(nameof(SensitiveRequest)).And.Contain(nameof(TestResponse));
        entry.Message.Contains("hunter2", StringComparison.Ordinal).Should().Be(logPayloads);
    }

    [Fact]
    public async Task should_log_the_value_or_the_error_inside_a_response()
    {
        // given
        var logger = new CapturingLogger<ResponseLoggingBehavior>();
        var behavior = new ResponseLoggingBehavior(logger, _PayloadsOn);
        Result<TestResponse>[] responses =
        [
            new TestResponse(),
            Error.Conflict("order:closed", "The order is closed."),
            default,
        ];

        // when
        foreach (var response in responses)
        {
            _ = await behavior.InvokeAsync(
                new TestRequest(),
                new RequestNext<TestRequest, Result<TestResponse>>((_, _) => ValueTask.FromResult(response), _Services),
                AbortToken
            );
        }

        // then
        logger.Entries.Should().HaveCount(3);
        logger.Entries[0].Message.Should().EndWith("TestResponse TestResponse { }");
        logger.Entries[1].Message.Should().Contain("ConflictError").And.Contain("order:closed");
        logger.Entries[2].Message.Should().EndWith("(unassigned result)");
    }

    [Fact]
    public async Task should_log_a_response_without_a_value_as_a_result()
    {
        // given
        var logger = new CapturingLogger<ResponseLoggingBehavior>();
        var behavior = new ResponseLoggingBehavior(logger, _PayloadsOn);

        // when
        _ = await behavior.InvokeAsync(
            new EmptyRequest(),
            new RequestNext<EmptyRequest, Result>((_, _) => ValueTask.FromResult(Result.Success), _Services),
            AbortToken
        );

        // then
        logger.Entries.Should().ContainSingle().Which.Message.Should().Contain("EmptyRequest { } Result");
    }

    [Fact]
    public async Task should_erase_a_classified_member_of_a_logged_request_payload_under_redaction()
    {
        // given
        using var sink = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(sink));
        services.AddHeadlessRedaction();
        await using var provider = services.BuildServiceProvider();
        var behavior = new RequestLoggingBehavior(
            provider.GetRequiredService<ILogger<RequestLoggingBehavior>>(),
            _PayloadsOn
        );

        // when
        _ = await behavior.InvokeAsync(
            new ClassifiedRequest("jane@example.test", "gold"),
            _CreateNext<ClassifiedRequest>(),
            AbortToken
        );

        // then
        sink.Messages.Should().ContainSingle().Which.Should().Contain("ClassifiedRequest { Email = , Tier = gold }");
    }

    private static RequestNext<TRequest, Result<TestResponse>> _CreateNext<TRequest>()
        where TRequest : IRequest<Result<TestResponse>>
    {
        return new((_, _) => ValueTask.FromResult<Result<TestResponse>>(new TestResponse()), _Services);
    }

    private static RequestNext<TestRequest, Result<TestResponse>> _CreateNext(TestResponse response, Action onInvoke)
    {
        return new(
            (_, _) =>
            {
                onInvoke();

                return ValueTask.FromResult<Result<TestResponse>>(response);
            },
            _Services
        );
    }

    private sealed record TestRequest : IRequest<Result<TestResponse>>;

    private sealed record TestResponse;

    private sealed record EmptyRequest : IRequest;

    private sealed record SensitiveRequest(string Password) : IRequest<Result<TestResponse>>;

    private sealed record ClassifiedRequest([property: PrivateData] string Email, string Tier)
        : IRequest<Result<TestResponse>>;

    private sealed class CapturingProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => owner.Messages.Add(formatter(state, exception));
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}
