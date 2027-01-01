// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.Results;
using Headless.Hosting;
using Headless.Mediator;
using Headless.Mediator.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>The validators of a request run as part of the send, with nothing to register for it.</summary>
public sealed class RequestValidationTests : TestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_log_failures_always_and_the_message_only_when_payloads_are_on(bool logPayloads)
    {
        // given
        var logger = new CapturingLogger<RequestValidation>();
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<ILogger<RequestValidation>>(logger);
            services.AddSingleton(new MediatorPayloadLogging(logPayloads));
            services.AddSingleton<IValidator<SecretRequest>, SecretRequestValidator>();
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        var result = await _Sender(scope).Send(new SecretRequest(ProductId: "", Password: "hunter2"), AbortToken);

        // then: the failure names the rejected property either way; the message content needs Development
        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeOfType<ValidationError>();
        var entry = logger.Messages.Should().ContainSingle().Subject;
        entry.Should().Contain("ProductId: 'Product Id' must not be empty.");
        entry.Contains("hunter2", StringComparison.Ordinal).Should().Be(logPayloads);
    }

    [Fact]
    public async Task should_call_the_handler_when_no_validators_are_registered()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        (await _Sender(scope).Send(new TestRequest(ProductId: ""), AbortToken)).ThrowIfFailed();

        _Calls(scope).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_call_the_handler_when_validators_return_no_failures()
    {
        await using var provider = _BuildProvider(services =>
            services.AddScoped<IValidator<TestRequest>, TestRequestValidator>()
        );
        await using var scope = provider.CreateAsyncScope();

        (await _Sender(scope).Send(new TestRequest(ProductId: "sku-1"), AbortToken)).ThrowIfFailed();

        _Calls(scope).Count.Should().Be(1);
    }

    [Fact]
    public async Task should_return_the_failures_of_every_validator_before_any_behavior_runs()
    {
        // given no logging and no registration for validation
        var behavior = new CountingBehavior();
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IRequestBehavior>(behavior);
            services.AddScoped<IValidator<TestRequest>, TestRequestValidator>();
            services.AddTransient<IValidator<TestRequest>, SecondTestRequestValidator>();
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        var result = await _Sender(scope).Send(new TestRequest(ProductId: ""), AbortToken);

        // then
        result.TryGetError(out var error).Should().BeTrue();
        var fields = error.Should().BeOfType<ValidationError>().Which.Errors;
        var rules = fields.Should().ContainSingle(field => field.Key == "productId").Which.Value;
        rules.Select(rule => rule.Code).Should().Equal("g:must_be_not_empty", "g:minimum_length");
        rules[1].Params.Should().Contain("MinLength", 3).And.NotContainKey("PropertyValue");
        behavior.Calls.Should().Be(0);
        _Calls(scope).Count.Should().Be(0);
    }

    [Fact]
    public async Task should_report_a_failure_that_a_validator_built_without_a_message()
    {
        // given
        await using var provider = _BuildProvider(services =>
            services.AddSingleton<IValidator<TestRequest>, SilentValidator>()
        );
        await using var scope = provider.CreateAsyncScope();

        // when
        var result = await _Sender(scope).Send(new TestRequest(ProductId: ""), AbortToken);

        // then
        result.TryGetError(out var error).Should().BeTrue();
        error
            .Should()
            .Be(
                Error.Validation(
                    "productId",
                    new ValidationError(CommonErrorCodes.ValidationFailed, CommonErrorCodes.ValidationFailed)
                )
            );
    }

    [Fact]
    public async Task should_validate_a_request_that_returns_a_response()
    {
        await using var provider = _BuildProvider(services =>
            services.AddSingleton<IValidator<SecretRequest>, SecretRequestValidator>()
        );
        await using var scope = provider.CreateAsyncScope();

        var refused = await _Sender(scope).Send(new SecretRequest("", "x"), AbortToken);
        var accepted = await _Sender(scope).Send(new SecretRequest("sku-1", "x"), AbortToken);

        refused.TryGetError(out var error).Should().BeTrue();
        error.Should().BeOfType<ValidationError>();
        accepted.GetValueOrThrow().Should().Be("sku-1");
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton, false)]
    [InlineData(ServiceLifetime.Singleton, true)]
    [InlineData(ServiceLifetime.Scoped, false)]
    [InlineData(ServiceLifetime.Scoped, true)]
    public async Task should_run_a_validator_once_when_the_module_and_the_host_register_it(
        ServiceLifetime lifetime,
        bool isHostFirst
    )
    {
        // given
        await using var provider = _BuildProvider(services =>
        {
            var hand = ServiceDescriptor.Describe(
                typeof(IValidator<TestRequest>),
                typeof(TestRequestValidator),
                lifetime
            );

            if (isHostFirst)
            {
                services.Add(hand);
            }

            // The generated module makes this call for every validator of its project.
            ModuleServices.AddRole<IValidator<TestRequest>, TestRequestValidator>(services, ServiceLifetime.Singleton);

            if (!isHostFirst)
            {
                services.Add(hand);
            }
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        var result = await _Sender(scope).Send(new TestRequest(ProductId: ""), AbortToken);

        // then
        result.TryGetError(out var error).Should().BeTrue();
        error
            .Should()
            .BeOfType<ValidationError>()
            .Which.Errors.Should()
            .ContainSingle()
            .Which.Value.Should()
            .ContainSingle();
    }

    [Fact]
    public async Task should_run_two_validators_of_one_class_that_the_host_made_itself()
    {
        // given - one class twice, each with its own arguments
        var probe = new OverlapProbe();
        probe.Release();
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IValidator<TestRequest>>(new SlowAsyncValidator(probe, "strict"));
            services.AddSingleton<IValidator<TestRequest>>(new SlowAsyncValidator(probe, "loose"));
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        (await _Sender(scope).Send(new TestRequest(ProductId: "sku-1"), AbortToken)).ThrowIfFailed();

        // then
        probe.Order.Should().Equal("strict", "loose");
    }

    [Fact]
    public async Task should_run_multiple_async_validators_one_at_a_time_in_registration_order()
    {
        // given
        var probe = new OverlapProbe();
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IValidator<TestRequest>>(new SlowAsyncValidator(probe, "first"));
            services.AddSingleton<IValidator<TestRequest>>(new SlowAsyncValidator(probe, "second"));
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        var handling = _Sender(scope).Send(new TestRequest(ProductId: "sku-1"), AbortToken).AsTask();

        try
        {
            await probe.FirstEntered.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

            // then - the first validator is held open, so a run that started the second beside it shows here
            probe.Order.Should().Equal("first");
        }
        finally
        {
            probe.Release();
        }

        (await handling.WaitAsync(TimeSpan.FromSeconds(30), AbortToken)).ThrowIfFailed();
        probe.MaxInFlight.Should().Be(1);
        probe.Order.Should().Equal("first", "second");
    }

    private static ServiceProvider _BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<HandlerCalls>();
        configure?.Invoke(services);
        services.AddRequestHandler<TestRequest, Result, TestRequestHandler>();
        services.AddRequestHandler<SecretRequest, Result<string>, SecretRequestHandler>();

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static ISender _Sender(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<ISender>();

    private static HandlerCalls _Calls(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<HandlerCalls>();

    internal sealed class HandlerCalls
    {
        public int Count { get; set; }
    }

    internal sealed class TestRequestHandler(HandlerCalls calls) : IRequestHandler<TestRequest>
    {
        public ValueTask<Result> HandleAsync(TestRequest request, CancellationToken cancellationToken)
        {
            calls.Count++;

            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class SecretRequestHandler : IRequestHandler<SecretRequest, Result<string>>
    {
        public ValueTask<Result<string>> HandleAsync(SecretRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>(request.ProductId);
    }

    private sealed class CountingBehavior : IRequestBehavior
    {
        public int Calls { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse>
        {
            Calls++;

            return next.Invoke(request, cancellationToken);
        }
    }

    internal sealed record TestRequest(string ProductId) : IRequest;

    internal sealed record SecretRequest(string ProductId, string Password) : IRequest<Result<string>>;

    private sealed class SecretRequestValidator : AbstractValidator<SecretRequest>
    {
        public SecretRequestValidator()
        {
            RuleFor(request => request.ProductId).NotEmpty();
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    private sealed class TestRequestValidator : AbstractValidator<TestRequest>
    {
        public TestRequestValidator()
        {
            RuleFor(request => request.ProductId).NotEmpty();
        }
    }

    private sealed class SilentValidator : AbstractValidator<TestRequest>
    {
        public SilentValidator()
        {
            RuleFor(request => request)
                .Custom((_, context) => context.AddFailure(new ValidationFailure(nameof(TestRequest.ProductId), null)));
        }
    }

    private sealed class OverlapProbe
    {
        private int _inFlight;
        private int _maxInFlight;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _order = new();
        private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public Task FirstEntered => _firstEntered.Task;

        public void Release() => _release.TrySetResult();

        public IReadOnlyList<string> Order => [.. _order];

        public async Task<bool> RunAsync(string name, CancellationToken cancellationToken)
        {
            _order.Enqueue(name);
            _firstEntered.TrySetResult();
            var current = Interlocked.Increment(ref _inFlight);
            int observed;

            do
            {
                observed = Volatile.Read(ref _maxInFlight);
            } while (
                current > observed && Interlocked.CompareExchange(ref _maxInFlight, current, observed) != observed
            );

            // Held open until the test releases it, so validators started together are certain to overlap.
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            Interlocked.Decrement(ref _inFlight);

            return true;
        }
    }

    private sealed class SlowAsyncValidator : AbstractValidator<TestRequest>
    {
        public SlowAsyncValidator(OverlapProbe probe, string name)
        {
            RuleFor(request => request.ProductId).MustAsync((_, ct) => probe.RunAsync(name, ct));
        }
    }

    private sealed class SecondTestRequestValidator : AbstractValidator<TestRequest>
    {
        public SecondTestRequestValidator()
        {
            RuleFor(request => request.ProductId).MinimumLength(3);
        }
    }
}
