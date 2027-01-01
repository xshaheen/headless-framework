// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>The order the schedule and execute chains run in, and what each middleware's <c>next</c> reaches.</summary>
public sealed class JobMiddlewarePipelineTests : TestBase
{
    private const string _Job = "tests.job";

    private readonly List<string> _calls = [];

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 3)]
    public async Task should_run_every_middleware_around_the_handler_in_priority_order(bool schedule, int count)
    {
        // when
        await _DispatchAsync(schedule, count);

        // then
        string[] expected =
        [
            .. Enumerable.Range(0, count).Select(static i => $"{i}.before"),
            "handler",
            .. Enumerable.Range(0, count).Reverse().Select(static i => $"{i}.after"),
        ];
        _calls.Should().Equal(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_the_rest_of_the_chain_again_when_a_middleware_calls_next_twice(bool schedule)
    {
        // when: the middle of three calls next twice
        await _DispatchAsync(schedule, count: 3, repeats: 1);

        // then: each call runs everything after it, and nothing before it
        _calls
            .Should()
            .Equal(
                "0.before",
                "1.before",
                "2.before",
                "handler",
                "2.after",
                "2.before",
                "handler",
                "2.after",
                "1.after",
                "0.after"
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_reach_the_handler_when_a_middleware_does_not_call_next(bool schedule)
    {
        // when
        await _DispatchAsync(schedule, count: 3, stopsAt: 1);

        // then
        _calls.Should().Equal("0.before", "1.before", "1.after", "0.after");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_hand_each_middleware_the_token_the_one_before_it_passed(bool schedule)
    {
        // given
        using var replacement = new CancellationTokenSource();
        var seen = new List<CancellationToken>();

        // when: the first middleware replaces the token
        await _DispatchAsync(
            schedule,
            count: 2,
            onEnter: (_, token) => seen.Add(token),
            passes: index => index == 0 ? replacement.Token : null
        );

        // then: the first middleware, the second, and the handler
        seen.Should().Equal(AbortToken, replacement.Token, replacement.Token);
    }

    private async Task _DispatchAsync(
        bool schedule,
        int count,
        int? repeats = null,
        int? stopsAt = null,
        Action<int, CancellationToken>? onEnter = null,
        Func<int, CancellationToken?>? passes = null
    )
    {
        var descriptor = new JobFunctionDescriptor(_Job, null, "", JobPriority.Normal, 0);

        async Task runAsync(int index, Func<CancellationToken, Task> next, CancellationToken token)
        {
            onEnter?.Invoke(index, token);
            _calls.Add($"{index}.before");
            var passed = passes?.Invoke(index) ?? token;

            if (stopsAt != index)
            {
                await next(passed);
            }

            if (repeats == index)
            {
                await next(passed);
            }

            _calls.Add($"{index}.after");
        }

        Task handlerAsync(CancellationToken token)
        {
            onEnter?.Invoke(count, token);
            _calls.Add("handler");
            return Task.CompletedTask;
        }

        // Registered last first, so the order the chain runs in comes from the priorities.
        var indexes = Enumerable.Range(0, count).Reverse().ToList();

        if (schedule)
        {
            await JobMiddlewarePipeline
                .Create(
                    indexes.ConvertAll(index => new JobScheduleMiddlewareRegistration(
                        $"m-{index}",
                        Function: null,
                        Priority: index,
                        (_, next, token) => new ValueTask(runAsync(index, t => next(t).AsTask(), token))
                    )),
                    []
                )
                .DispatchScheduleAsync(
                    new(descriptor, null!, null!),
                    token => new ValueTask(handlerAsync(token)),
                    AbortToken
                );

            return;
        }

        var result = await JobMiddlewarePipeline
            .Create(
                [],
                indexes.ConvertAll(index => new JobExecuteMiddlewareRegistration(
                    $"m-{index}",
                    Function: null,
                    Priority: index,
                    async (_, next, token) =>
                    {
                        var outcome = Result.Success;
                        await runAsync(index, async t => outcome = await next(t), token);

                        return outcome;
                    }
                ))
            )
            .DispatchExecuteAsync(
                new(descriptor, null!, null!, 0, null!),
                async token =>
                {
                    await handlerAsync(token);

                    return Error.Conflict("orders:closed", "The order is closed.");
                },
                AbortToken
            );

        // A middleware that never calls next decides the outcome itself.
        result.IsSuccess.Should().Be(stopsAt is not null, "the handler's outcome passes through every middleware");
    }
}
