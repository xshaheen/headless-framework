// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// The resource-less <c>RunAsync</c>: no transaction stands behind the unit, so the outcome rules show only in the
/// callbacks, the unit's state, and what reaches the caller.
/// </summary>
public sealed class UnitOfWorkFactoryRunAsyncTests : TestBase
{
    private static readonly Error _Refused = new ConflictError("test:refused", "The block refused.");

    private readonly IUnitOfWorkFactory _factory = new UnitOfWorkFactory(new CapturingLogger<UnitOfWorkFactory>());

    [Fact]
    public async Task should_complete_and_run_the_completion_callbacks_when_the_block_succeeds()
    {
        var probe = new UnitProbe();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        CancellationToken received = default;

        await _factory.RunAsync(
            (unit, ct) =>
            {
                probe.Observe(unit);
                received = ct;
                probe.Completions.Should().Be(0, "completion waits for the block to return");

                return Task.CompletedTask;
            },
            cancellation.Token
        );

        received.Should().Be(cancellation.Token);
        probe.Completions.Should().Be(1);
        probe.Failures.Should().BeEmpty();
        probe.Unit!.State.Should().Be(UnitOfWorkState.Completed);
        probe.Unit.Resource.Should().BeNull();
    }

    [Fact]
    public async Task should_return_the_value_of_a_block_after_completing()
    {
        var probe = new UnitProbe();

        var value = await _factory.RunAsync(
            (unit, _) =>
            {
                probe.Observe(unit);

                return Task.FromResult(42);
            },
            AbortToken
        );

        value.Should().Be(42);
        probe.Completions.Should().Be(1);
        probe.Failures.Should().BeEmpty();
    }

    [Fact]
    public async Task should_run_the_failure_callbacks_and_return_the_error_when_the_block_returns_a_failed_result()
    {
        var probe = new UnitProbe();

        var result = await _factory.RunAsync<Result>(
            (unit, _) =>
            {
                probe.Observe(unit);

                return Task.FromResult<Result>(_Refused);
            },
            AbortToken
        );

        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_Refused);
        probe.Completions.Should().Be(0);
        probe.Failures.Should().ContainSingle().Which.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        probe.Unit!.State.Should().Be(UnitOfWorkState.Failed);
    }

    [Fact]
    public async Task should_run_the_failure_callbacks_and_surface_the_exception_when_the_block_throws()
    {
        var probe = new UnitProbe();
        var fault = new InvalidOperationException("boom");

        var act = () =>
            _factory.RunAsync(
                (unit, _) =>
                {
                    probe.Observe(unit);

                    return Task.FromException(fault);
                },
                AbortToken
            );

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Should().BeSameAs(fault);
        probe.Completions.Should().Be(0);
        probe.Failures.Should().ContainSingle().Which.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        probe.Unit!.State.Should().Be(UnitOfWorkState.Failed);
    }

    [Fact]
    public async Task should_throw_and_run_the_failure_callbacks_when_a_marked_unit_reports_success()
    {
        var probe = new UnitProbe();

        var act = () =>
            _factory.RunAsync(
                (unit, _) =>
                {
                    probe.Observe(unit);
                    unit.MarkRollbackOnly(_Refused);

                    return Task.CompletedTask;
                },
                AbortToken
            );

        var thrown = (await act.Should().ThrowAsync<UnitOfWorkRollbackOnlyException>()).Which;
        thrown.Error.Should().BeSameAs(_Refused);
        probe.Completions.Should().Be(0);
        var failure = probe.Failures.Should().ContainSingle().Which;
        failure.Reason.Should().Be(UnitOfWorkFailureReason.RolledBack);
        failure.Exception.Should().BeSameAs(thrown);
    }

    [Fact]
    public async Task should_not_complete_a_unit_the_block_rolled_back()
    {
        var probe = new UnitProbe();

        var value = await _factory.RunAsync(
            async (unit, _) =>
            {
                probe.Observe(unit);
                await unit.RollbackAsync();

                return 7;
            },
            AbortToken
        );

        value.Should().Be(7);
        probe.Completions.Should().Be(0);
        probe.Failures.Should().ContainSingle();
    }

    [Fact]
    public async Task should_open_its_own_unit_for_a_call_made_inside_another_block()
    {
        var outer = new UnitProbe();
        var inner = new UnitProbe();

        var result = await _factory.RunAsync<Result>(
            async (unit, ct) =>
            {
                outer.Observe(unit);

                await _factory.RunAsync(
                    (nested, _) =>
                    {
                        inner.Observe(nested);

                        return Task.CompletedTask;
                    },
                    ct
                );

                inner.Completions.Should().Be(1, "the inner unit completes with its own block");
                outer.Completions.Should().Be(0);

                return _Refused;
            },
            AbortToken
        );

        result.IsSuccess.Should().BeFalse();
        inner.Unit.Should().NotBeSameAs(outer.Unit);
        inner.Failures.Should().BeEmpty();
        outer.Failures.Should().ContainSingle();
    }

    private sealed class UnitProbe
    {
        public int Completions { get; private set; }

        public List<UnitOfWorkFailure> Failures { get; } = [];

        public IUnitOfWork? Unit { get; private set; }

        public void Observe(IUnitOfWork unit)
        {
            Unit = unit;
            unit.OnCompleted(() =>
            {
                Completions++;

                return ValueTask.CompletedTask;
            });
            unit.OnFailed(failure =>
            {
                Failures.Add(failure);

                return ValueTask.CompletedTask;
            });
        }
    }
}
