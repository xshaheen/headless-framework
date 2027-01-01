// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Hosting;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// What a send does, through the handlers that the module generated for this project registers.
/// </summary>
public sealed class SenderTests : TestBase
{
    [Fact]
    public async Task should_return_the_response_of_the_handler()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var response = (await _Sender(scope).Send(new GetGreeting("Ada"), AbortToken)).GetValueOrThrow();

        response.Should().Be("Hello Ada");
    }

    [Fact]
    public async Task should_return_a_struct_response()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var response = (await _Sender(scope).Send(new CountLetters("four"), AbortToken)).GetValueOrThrow();

        response.Should().Be(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_a_request_that_returns_nothing(bool withBehavior)
    {
        await using var provider = _BuildProvider(services =>
        {
            if (withBehavior)
            {
                services.AddSingleton<IRequestBehavior>(new TracingBehavior("outer"));
            }
        });
        await using var scope = provider.CreateAsyncScope();

        (await _Sender(scope).Send(new Record("sent"), AbortToken)).ThrowIfFailed();

        _Trace(scope).Should().Equal(withBehavior ? ["outer>", "handler:sent", "<outer"] : ["handler:sent"]);
    }

    [Fact]
    public async Task should_wait_for_a_handler_that_returns_nothing_and_finishes_later()
    {
        // given
        await using var provider = _BuildProvider(services =>
            services.AddSingleton<IRequestBehavior>(new TracingBehavior("outer"))
        );
        await using var scope = provider.CreateAsyncScope();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        var sent = _Sender(scope).Send(new WaitFor(gate.Task), AbortToken).AsTask();
        var finishedEarly = sent.IsCompleted;
        gate.SetResult();
        (await sent).ThrowIfFailed();

        // then
        finishedEarly.Should().BeFalse();
        _Trace(scope).Should().Equal("outer>", "handler:waited", "<outer");
    }

    [Fact]
    public async Task should_hand_back_the_task_of_the_handler_when_nothing_runs_around_it()
    {
        // given a handler that waits, so that any wrapper would need a task of its own
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var nothing = new TaskCompletionSource<Result>();
        var number = new TaskCompletionSource<Result<int>>();

        // when
        var sentNothing = _Sender(scope).Send(new Forward(nothing.Task), AbortToken).AsTask();
        var sentNumber = _Sender(scope).Send(new ForwardNumber(number.Task), AbortToken).AsTask();

        // then
        sentNothing.Should().BeSameAs(nothing.Task);
        sentNumber.Should().BeSameAs(number.Task);
        nothing.SetResult(Result.Success);
        number.SetResult(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_throw_what_the_handler_throws(bool withBehavior)
    {
        await using var provider = _BuildProvider(services =>
        {
            if (withBehavior)
            {
                services.AddSingleton<IRequestBehavior>(new TracingBehavior("outer"));
            }
        });
        await using var scope = provider.CreateAsyncScope();
        var failure = new InvalidDataException("handler failed");

        var sendNothing = async () =>
            await _Sender(scope).Send(new Forward(Task.FromException<Result>(failure)), AbortToken);
        var sendNumber = async () =>
            await _Sender(scope).Send(new ForwardNumber(Task.FromException<Result<int>>(failure)), AbortToken);

        (await sendNothing.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
        (await sendNumber.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task should_run_the_behaviors_in_the_order_of_their_registration()
    {
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IRequestBehavior>(new TracingBehavior("first"));
            services.AddScoped<IRequestBehavior>(_ => new TracingBehavior("second"));
            services.AddTransient<IRequestBehavior>(_ => new TracingBehavior("third"));
        });
        await using var scope = provider.CreateAsyncScope();

        (await _Sender(scope).Send(new Record("x"), AbortToken)).ThrowIfFailed();

        _Trace(scope).Should().Equal("first>", "second>", "third>", "handler:x", "<third", "<second", "<first");
    }

    [Fact]
    public async Task should_run_the_rest_of_the_way_again_when_a_behavior_calls_next_twice()
    {
        // given
        var validator = new CountingValidator();
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IRequestBehavior, TwiceBehavior>();
            services.AddSingleton<IRequestBehavior>(new TracingBehavior("inner"));
            services.AddSingleton<IValidator<Record>>(validator);
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        (await _Sender(scope).Send(new Record("x"), AbortToken)).ThrowIfFailed();

        // then the behavior inside and the handler run twice, and the validators once
        _Trace(scope).Should().Equal("inner>", "handler:x", "<inner", "inner>", "handler:x", "<inner");
        validator.Calls.Should().Be(1);
    }

    [Fact]
    public async Task should_not_run_the_handler_when_a_behavior_answers()
    {
        // given
        await using var provider = _BuildProvider(services =>
        {
            services.AddSingleton<IRequestBehavior>(new TracingBehavior("outer"));
            services.AddSingleton<IRequestBehavior, AnsweringBehavior>();
            services.AddSingleton<IRequestBehavior>(new TracingBehavior("inner"));
        });
        await using var scope = provider.CreateAsyncScope();

        // when
        var withValue = await _Sender(scope).Send(new GetGreeting("Ada"), AbortToken);
        var withoutValue = await _Sender(scope).Send(new Record("x"), AbortToken);

        // then
        var answer = Error.Conflict("test:answered", "Answered.");
        withValue.Should().Be(Result<string>.Failure(answer));
        withoutValue.Should().Be(Result.Failure(answer));
        _Trace(scope).Should().Equal("outer>", "<outer", "outer>", "<outer");
    }

    [Fact]
    public async Task should_pass_on_the_request_and_the_token_a_behavior_gives_to_next()
    {
        // given
        using var replaced = new CancellationTokenSource();
        await using var provider = _BuildProvider(services =>
            services.AddSingleton<IRequestBehavior>(new ReplacingBehavior(new GetToken("replaced"), replaced.Token))
        );
        await using var scope = provider.CreateAsyncScope();

        // when
        var (name, token) = (await _Sender(scope).Send(new GetToken("sent"), AbortToken)).GetValueOrThrow();

        // then
        name.Should().Be("replaced");
        token.Should().Be(replaced.Token);
    }

    [Fact]
    public async Task should_give_the_handler_the_token_of_the_sender()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var (_, token) = (await _Sender(scope).Send(new GetToken("sent"), AbortToken)).GetValueOrThrow();

        token.Should().Be(AbortToken);
    }

    [Fact]
    public async Task should_resolve_the_handler_from_the_scope_of_the_sender()
    {
        await using var provider = _BuildProvider(services => services.AddSingleton<IRequestBehavior, ScopeBehavior>());
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        (await _Sender(first).Send(new Record("first"), AbortToken)).ThrowIfFailed();
        (await _Sender(second).Send(new Record("second"), AbortToken)).ThrowIfFailed();

        _Trace(first).Should().Equal("scope", "handler:first");
        _Trace(second).Should().Equal("scope", "handler:second");
    }

    [Fact]
    public async Task should_send_from_a_handler()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var response = (await _Sender(scope).Send(new GetLoudGreeting("Ada"), AbortToken)).GetValueOrThrow();

        response.Should().Be("HELLO ADA");
    }

    [Fact]
    public async Task should_send_a_request_with_two_responses_to_the_handler_of_the_response_asked_for()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var request = new Describe("four");

        var text = (await _Sender(scope).Send<Result<string>>(request, AbortToken)).GetValueOrThrow();
        var length = (await _Sender(scope).Send<Result<int>>(request, AbortToken)).GetValueOrThrow();

        text.Should().Be("four");
        length.Should().Be(4);
    }

    [Fact]
    public async Task should_send_by_the_runtime_type_of_a_request_held_as_its_interface()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        IRequest<Result<string>> request = new GetGreeting("Ada");

        var response = (await _Sender(scope).Send(request, AbortToken)).GetValueOrThrow();

        response.Should().Be("Hello Ada");
    }

    [Fact]
    public async Task should_name_the_request_when_no_handler_is_registered()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var withResponse = async () => await _Sender(scope).Send(new Orphan(), AbortToken);
        var withoutResponse = async () => await _Sender(scope).Send(new SilentOrphan(), AbortToken);

        (await withResponse.Should().ThrowExactlyAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain(typeof(Orphan).ToString())
            .And.Contain("IRequestHandler<Orphan, Result<Int32>>")
            .And.Contain("AddModule<TModule>()")
            .And.NotContain("base type");
        (await withoutResponse.Should().ThrowExactlyAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain(typeof(SilentOrphan).ToString())
            .And.Contain("IRequestHandler<SilentOrphan>");
    }

    [Fact]
    public async Task should_not_send_a_derived_request_to_the_handler_of_its_base()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var act = async () => await _Sender(scope).Send(new DerivedGreeting("Ada"), AbortToken);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain($"'{typeof(DerivedGreeting)}'")
            .And.Contain($"'{typeof(GetGreetingHandler)}' handles its base type '{typeof(GetGreeting)}'");
    }

    [Fact]
    public async Task should_reject_a_null_request()
    {
        await using var provider = _BuildProvider();
        await using var scope = provider.CreateAsyncScope();

        var withResponse = async () => await _Sender(scope).Send((GetGreeting)null!, AbortToken);
        var withoutResponse = async () => await _Sender(scope).Send((Record)null!, AbortToken);

        await withResponse.Should().ThrowExactlyAsync<ArgumentNullException>().WithParameterName("request");
        await withoutResponse.Should().ThrowExactlyAsync<ArgumentNullException>().WithParameterName("request");
    }

    private static ServiceProvider _BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddModule<TestAssemblyModule>();
        services.AddScoped<Trace>();
        services.AddScoped<RequestValidationTests.HandlerCalls>();
        configure?.Invoke(services);

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static ISender _Sender(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<ISender>();

    private static Trace _Trace(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<Trace>();

    /// <summary>What ran in one scope, in order.</summary>
    internal sealed class Trace : List<string>;

    internal record GetGreeting(string Name) : IRequest<Result<string>>;

    internal sealed record DerivedGreeting(string Name) : GetGreeting(Name);

    internal sealed class GetGreetingHandler : IRequestHandler<GetGreeting, Result<string>>
    {
        public ValueTask<Result<string>> HandleAsync(GetGreeting request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>($"Hello {request.Name}");
    }

    internal sealed record GetLoudGreeting(string Name) : IRequest<Result<string>>;

    internal sealed class GetLoudGreetingHandler(ISender sender) : IRequestHandler<GetLoudGreeting, Result<string>>
    {
        public async ValueTask<Result<string>> HandleAsync(
            GetLoudGreeting request,
            CancellationToken cancellationToken
        ) => (await sender.Send(new GetGreeting(request.Name), cancellationToken)).GetValueOrThrow().ToUpperInvariant();
    }

    internal sealed record CountLetters(string Text) : IRequest<Result<int>>;

    internal sealed class CountLettersHandler : IRequestHandler<CountLetters, Result<int>>
    {
        public ValueTask<Result<int>> HandleAsync(CountLetters request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<int>>(request.Text.Length);
    }

    internal sealed record Record(string Text) : IRequest;

    internal sealed record WaitFor(Task Gate) : IRequest;

    internal sealed record Forward(Task<Result> Task) : IRequest;

    internal sealed record ForwardNumber(Task<Result<int>> Task) : IRequest<Result<int>>;

    // One class may handle several requests.
    internal sealed class TaskHandler(Trace trace)
        : IRequestHandler<Record>,
            IRequestHandler<WaitFor>,
            IRequestHandler<Forward>,
            IRequestHandler<ForwardNumber, Result<int>>
    {
        public ValueTask<Result> HandleAsync(Record request, CancellationToken cancellationToken)
        {
            trace.Add($"handler:{request.Text}");

            return ValueTask.FromResult(Result.Success);
        }

        public async ValueTask<Result> HandleAsync(WaitFor request, CancellationToken cancellationToken)
        {
            await request.Gate;
            trace.Add("handler:waited");

            return Result.Success;
        }

        public ValueTask<Result> HandleAsync(Forward request, CancellationToken cancellationToken) => new(request.Task);

        public ValueTask<Result<int>> HandleAsync(ForwardNumber request, CancellationToken cancellationToken) =>
            new(request.Task);
    }

    internal sealed record GetToken(string Name) : IRequest<Result<(string Name, CancellationToken Token)>>;

    internal sealed class GetTokenHandler : IRequestHandler<GetToken, Result<(string Name, CancellationToken Token)>>
    {
        public ValueTask<Result<(string Name, CancellationToken Token)>> HandleAsync(
            GetToken request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<Result<(string Name, CancellationToken Token)>>((request.Name, cancellationToken));
    }

    internal sealed record Describe(string Text) : IRequest<Result<string>>, IRequest<Result<int>>;

    internal sealed class DescribeHandler
        : IRequestHandler<Describe, Result<string>>,
            IRequestHandler<Describe, Result<int>>
    {
        ValueTask<Result<string>> IRequestHandler<Describe, Result<string>>.HandleAsync(
            Describe request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<Result<string>>(request.Text);

        ValueTask<Result<int>> IRequestHandler<Describe, Result<int>>.HandleAsync(
            Describe request,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<Result<int>>(request.Text.Length);
    }

    internal sealed record Orphan : IRequest<Result<int>>;

    internal sealed record SilentOrphan : IRequest;

    private sealed class TracingBehavior(string name) : IRequestBehavior
    {
        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse>
        {
            var trace = next.Services.GetRequiredService<Trace>();
            trace.Add($"{name}>");
            var response = await next.Invoke(request, cancellationToken);
            trace.Add($"<{name}");

            return response;
        }
    }

    private sealed class ScopeBehavior : IRequestBehavior
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse>
        {
            next.Services.GetRequiredService<Trace>().Add("scope");

            return next.Invoke(request, cancellationToken);
        }
    }

    private sealed class TwiceBehavior : IRequestBehavior
    {
        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse>
        {
            _ = await next.Invoke(request, cancellationToken);

            return await next.Invoke(request, cancellationToken);
        }
    }

    private sealed class AnsweringBehavior : IRequestBehavior
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse>
        {
            return ValueTask.FromResult(TResponse.Failure(Error.Conflict("test:answered", "Answered.")));
        }
    }

    private sealed class ReplacingBehavior(IBaseRequest replacement, CancellationToken token) : IRequestBehavior
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request,
            RequestNext<TRequest, TResponse> next,
            CancellationToken cancellationToken
        )
            where TRequest : IBaseRequest
            where TResponse : IResultFactory<TResponse> => next.Invoke((TRequest)replacement, token);
    }

    private sealed class CountingValidator : AbstractValidator<Record>
    {
        public CountingValidator()
        {
            RuleFor(request => request.Text).Must(_ => ++Calls > 0);
        }

        public int Calls { get; private set; }
    }
}
