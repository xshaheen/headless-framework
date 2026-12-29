// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class PlainResultTests
{
    private static readonly NotFoundError _Missing = Error.NotFound("order:not_found", "The order was not found.");

    [Fact]
    public void should_convert_a_returned_success_and_a_returned_error()
    {
        static Result cancel(int id)
        {
            if (id == 7)
            {
                return _Missing;
            }

            return Result.Success;
        }

        cancel(1).IsSuccess.Should().BeTrue();
        cancel(1).TryGetError(out var noError).Should().BeFalse();
        noError.Should().BeNull();

        cancel(7).IsSuccess.Should().BeFalse();
        cancel(7).TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(_Missing);
    }

    [Fact]
    public void should_convert_both_arms_of_a_conditional_and_a_switch()
    {
        static Result cancel(bool allowed) => allowed ? Result.Success : Error.Forbidden("Not yours.");
        static Result refuse(bool missing) => missing ? _Missing : Error.Conflict("order:closed", "Closed.");
        static Result pick(int kind) =>
            kind switch
            {
                0 => Result.Success,
                1 => Error.Forbidden("Not yours."),
                _ => _Missing,
            };

        cancel(allowed: true).IsSuccess.Should().BeTrue();
        cancel(allowed: false).TryGetError(out var error).Should().BeTrue();
        error.Should().BeOfType<ForbiddenError>();
        refuse(missing: true).IsSuccess.Should().BeFalse();
        refuse(missing: false).IsSuccess.Should().BeFalse();
        pick(0).IsSuccess.Should().BeTrue();
        pick(1).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void should_pass_the_error_of_a_valued_result_on()
    {
        static Result forward(Result<int> inner) => inner.TryGetError(out var error) ? error : Result.Success;

        forward(5).IsSuccess.Should().BeTrue();
        forward(_Missing).Should().Be(Result.Failure(_Missing));
    }

    [Fact]
    public void should_fail_from_generic_code_that_does_not_know_the_result_type()
    {
        static TResponse deny<TResponse>()
            where TResponse : IResultFactory<TResponse> => TResponse.Failure(_Missing);

        deny<Result>().Should().Be(Result.Failure(_Missing));
    }

    [Fact]
    public void should_expose_the_outcome_of_either_result_type_to_code_that_does_not_know_which()
    {
        static Error? failureOf<T>(T value) => ResultOutcome.TryGetError(value, out var error) ? error : null;

        failureOf(Result.Failure(_Missing)).Should().BeSameAs(_Missing);
        failureOf(Result<int>.Failure(_Missing)).Should().BeSameAs(_Missing);
        failureOf(Result.Success).Should().BeNull();
        failureOf((Result<int>)5).Should().BeNull();
        failureOf(5).Should().BeNull();
        failureOf<object?>(null).Should().BeNull();
        failureOf<object>(Result.Failure(_Missing)).Should().BeSameAs(_Missing);

        var plain = () => failureOf(default(Result));
        var valued = () => failureOf(default(Result<int>));
        plain.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
        valued.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
    }

    [Fact]
    public void should_read_the_outcome_of_a_success_without_allocating()
    {
        Result<int> five = 5;
        _ = ResultOutcome.TryGetError(Result.Success, out _);
        _ = ResultOutcome.TryGetError(five, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var plain = ResultOutcome.TryGetError(Result.Success, out _);
        var valued = ResultOutcome.TryGetError(five, out _);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        plain.Should().BeFalse();
        valued.Should().BeFalse();
        allocated.Should().Be(0);
    }

    [Fact]
    public void should_throw_the_error_of_a_failure_and_nothing_for_a_success()
    {
        var succeed = () => Result.Success.ThrowIfFailed();
        var fail = () => Result.Failure(_Missing).ThrowIfFailed();

        succeed.Should().NotThrow();
        fail.Should().Throw<NotFoundException>().Which.Error.Should().BeSameAs(_Missing);
    }

    [Fact]
    public void should_turn_both_outcomes_into_one_value()
    {
        Result.Success.Match(() => "done", error => error.Code).Should().Be("done");
        Result.Failure(_Missing).Match(() => "done", error => error.Code).Should().Be(_Missing.Code);
    }

    [Fact]
    public void should_compare_by_outcome_and_error()
    {
        Result.Success.Should().Be(Result.Success);
        Result.Failure(Error.NotFound(_Missing.Code, _Missing.Message)).Should().Be(Result.Failure(_Missing));
        Result.Failure(_Missing).Should().NotBe(Result.Success);
        Result.Success.Should().NotBe(default(Result));
    }

    [Fact]
    public void should_refuse_to_read_a_result_that_was_never_assigned()
    {
        Action[] reads =
        [
            () => _ = default(Result).IsSuccess,
            () => default(Result).TryGetError(out _),
            () => default(Result).Match(() => 1, _ => 2),
            () => default(Result).ThrowIfFailed(),
        ];

        foreach (var read in reads)
        {
            read.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
        }
    }

    [Fact]
    public void should_describe_every_state_without_throwing()
    {
        Result.Success.ToString().Should().Be("Success");
        Result.Failure(_Missing).ToString().Should().Be($"{_Missing.Code}: {_Missing.Message}");
        default(Result).ToString().Should().Be("(unassigned result)");
        default(Result).Equals(default).Should().BeTrue();
        default(Result).GetHashCode().Should().Be(default(Result).GetHashCode());
    }

    [Fact]
    public void should_refuse_a_null_error()
    {
        Error missing = null!;
        var converted = () => (Result)missing;
        var created = () => Result.Failure(missing);

        converted.Should().Throw<ArgumentNullException>();
        created.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_refuse_to_serialize_through_reflection_and_through_a_source_generated_contract()
    {
        var context = PlainResultTestsJsonContext.Default;

        Action[] uses =
        [
            () => JsonSerializer.Serialize(Result.Success),
            () => _ = JsonSerializer.Deserialize<Result>("{}"),
            () => JsonSerializer.Serialize(Result.Success, typeof(Result), context),
            () => JsonSerializer.Serialize(new PlainResultEnvelope(_Missing), typeof(PlainResultEnvelope), context),
        ];

        foreach (var use in uses)
        {
            use.Should().Throw<NotSupportedException>().WithMessage("*not a JSON contract*ToHttpResult().*");
        }
    }

    [Fact]
    public void should_succeed_and_be_read_without_allocating()
    {
        // Warm up, so the measured pass counts no type loading.
        _ReadEveryWay();
        var before = GC.GetAllocatedBytesForCurrentThread();

        var succeeded = 0;

        for (var i = 0; i < 1_000; i++)
        {
            succeeded += _ReadEveryWay();
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        succeeded.Should().Be(1_000);
        allocated.Should().Be(0);

        static int _ReadEveryWay()
        {
            var result = Result.Success;
            result.ThrowIfFailed();

            return result.IsSuccess && !result.TryGetError(out _) ? result.Match(static () => 1, static _ => 0) : 0;
        }
    }
}

internal sealed record PlainResultEnvelope(Result Outcome);

[JsonSerializable(typeof(Result))]
[JsonSerializable(typeof(PlainResultEnvelope))]
internal sealed partial class PlainResultTestsJsonContext : JsonSerializerContext;
