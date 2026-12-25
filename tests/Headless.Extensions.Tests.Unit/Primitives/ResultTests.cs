// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ResultTests
{
    private static readonly NotFoundError _Missing = Error.NotFound("Order", 7);

    [Fact]
    public void should_convert_a_returned_value_and_a_returned_error()
    {
        _Find(id: 1).Should().Be(_Find(id: 1));
        _Find(id: 1).TryGetValue(out var order).Should().BeTrue();
        order.Should().Be(new Order(1));

        _Find(id: 7).TryGetError(out var error).Should().BeTrue();
        error.Should().Be(_Missing);
    }

    [Fact]
    public void should_convert_both_arms_of_a_conditional()
    {
        static Result<Order> find(bool exists) => exists ? new Order(1) : Error.NotFound("Order", 1);

        find(exists: true).IsSuccess.Should().BeTrue();
        find(exists: false).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void should_match_the_value_and_every_error_kind_without_a_default_arm()
    {
        // The build treats the compiler's missing-case warning as an error, so this compiles only while it is complete.
        static string describe(Result<Order> result) =>
            result switch
            {
                Order order => $"order {order.Id}",
                NotFoundError notFound => $"missing {notFound.Key}",
                Error error => error.Code,
            };

        describe(new Order(1)).Should().Be("order 1");
        describe(_Missing).Should().Be("missing 7");
        describe(Error.Conflict("order:closed", "Closed.")).Should().Be("order:closed");
    }

    [Fact]
    public void should_hold_a_value_type_an_interface_and_an_error_as_the_value()
    {
        Result<int> number = 5;
        IReadOnlyList<int> source = [1, 2];
        Result<IReadOnlyList<int>> list = source;

        number.TryGetValue(out var five).Should().BeTrue();
        five.Should().Be(5);
        list.TryGetValue(out var items).Should().BeTrue();
        items.Should().Equal(1, 2);
    }

    [Fact]
    public void should_succeed_without_a_value()
    {
        static Result<Success> cancel(bool allowed) => allowed ? Result.Success : Error.Forbidden("Not yours.");

        cancel(allowed: true).IsSuccess.Should().BeTrue();
        cancel(allowed: true).Should().Be((Result<Success>)Result.Success);
        cancel(allowed: false).TryGetError(out var error).Should().BeTrue();
        error.Should().BeOfType<ForbiddenError>();
    }

    [Fact]
    public void should_fail_from_generic_code_that_does_not_know_the_value_type()
    {
        static TResponse deny<TResponse>()
            where TResponse : IResultFactory<TResponse> => TResponse.Failure(Error.Unauthorized());

        deny<Result<Order>>().TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(UnauthorizedError.Instance);
    }

    [Fact]
    public void should_read_the_value_and_the_error_together()
    {
        _Find(id: 1).TryGetValue(out var order, out var noError).Should().BeTrue();
        order.Should().Be(new Order(1));
        noError.Should().BeNull();

        _Find(id: 7).TryGetValue(out var noOrder, out var error).Should().BeFalse();
        noOrder.Should().BeNull();
        error.Should().Be(_Missing);
    }

    [Fact]
    public void should_turn_both_outcomes_into_one_value()
    {
        _Find(id: 1).Match(order => order.Id, _ => -1).Should().Be(1);
        _Find(id: 7).Match(order => order.Id, _ => -1).Should().Be(-1);
    }

    [Fact]
    public void should_map_the_value_and_pass_the_error_through()
    {
        _Find(id: 1).Map(order => order.Id).Should().Be((Result<int>)1);

        _Find(id: 7).Map(order => order.Id).TryGetError(out var error).Should().BeTrue();
        error.Should().Be(_Missing);
    }

    [Fact]
    public void should_compare_by_outcome_and_content()
    {
        (_Find(id: 1) == _Find(id: 1)).Should().BeTrue();
        (_Find(id: 1) != _Find(id: 2)).Should().BeTrue();
        (_Find(id: 7) == _Find(id: 7)).Should().BeTrue();
        _Find(id: 7).GetHashCode().Should().Be(_Find(id: 7).GetHashCode());
        ((Result<Success>)Result.Success).Should().NotBe(default(Result<Success>));
    }

    [Fact]
    public void should_describe_the_outcome()
    {
        ((Result<int>)5).ToString().Should().Be("5");
        ((Result<Success>)Result.Success).ToString().Should().Be("Success");
        _Find(id: 7).ToString().Should().Be("notfound:order: Order with key '7' was not found.");
        default(Result<int>).ToString().Should().Be("(unassigned result)");
    }

    [Fact]
    public void should_refuse_to_read_a_result_that_was_never_assigned()
    {
        Func<object?>[] reads =
        [
            () => default(Result<Order>).IsSuccess,
            () => default(Result<Order>).TryGetValue(out _),
            () => default(Result<Order>).TryGetValue(out _, out _),
            () => default(Result<Order>).TryGetError(out _),
            () => default(Result<Order>).Match(_ => 1, _ => 2),
            () => default(Result<Order>).Map(order => order.Id),
            () =>
                default(Result<Order>) switch
                {
                    Order => 1,
                    Error => 2,
                },
        ];

        foreach (var read in reads)
        {
            read.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
        }
    }

    [Fact]
    public void should_compare_and_describe_a_result_that_was_never_assigned()
    {
        // A dictionary key, a record member, or a debugger compares and prints a default result, so none of it throws.
        var unassigned = default(Result<Order>);

        unassigned.Equals(default).Should().BeTrue();
        unassigned.Equals(_Find(id: 1)).Should().BeFalse();
        unassigned.GetHashCode().Should().Be(default(Result<Order>).GetHashCode());
        unassigned.ToString().Should().Be("(unassigned result)");
    }

    [Fact]
    public void should_refuse_a_null_value_and_a_null_error()
    {
        string missing = null!;
        var value = () => (Result<string>)missing;
        var error = () => Result<string>.Failure(null!);

        value.Should().Throw<ArgumentNullException>();
        error.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_refuse_to_serialize_and_say_what_to_do_instead()
    {
        var write = () => JsonSerializer.Serialize(_Find(id: 1));
        var read = () => JsonSerializer.Deserialize<Result<Order>>("{}");

        write.Should().Throw<NotSupportedException>().WithMessage("*not a JSON contract*");
        read.Should().Throw<NotSupportedException>().WithMessage("*not a JSON contract*");
    }

    [Fact]
    public void should_refuse_a_source_generated_contract_with_the_same_message()
    {
        Result<ResultJsonOrder> order = new ResultJsonOrder(1);
        var context = ResultTestsJsonContext.Default;

        Action[] uses =
        [
            () => JsonSerializer.Serialize(order, typeof(Result<ResultJsonOrder>), context),
            () => JsonSerializer.Deserialize("{}", typeof(Result<ResultJsonOrder>), context),
            () => JsonSerializer.Serialize(new ResultJsonEnvelope(order), typeof(ResultJsonEnvelope), context),
            () => JsonSerializer.Deserialize("""{"Outcome":{}}""", typeof(ResultJsonEnvelope), context),
        ];

        foreach (var use in uses)
        {
            use.Should().Throw<NotSupportedException>().WithMessage("*not a JSON contract*serialize the value*");
        }
    }

    [Fact]
    public void should_read_a_value_type_without_allocating()
    {
        // Warm up, so the measured pass counts no type loading.
        _ReadEveryWay(1);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var total = 0;

        for (var i = 0; i < 1_000; i++)
        {
            total += _ReadEveryWay(i);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        total.Should().Be(3 * 499_500);
        allocated.Should().Be(0);

        static int _ReadEveryWay(int value)
        {
            Result<int> result = value;
            var matched = result switch
            {
                int number => number,
                Error => -1,
            };

            return result.TryGetValue(out var read) && result.TryGetValue(out var again, out _)
                ? matched + read + again
                : -1;
        }
    }

    private static Result<Order> _Find(int id)
    {
        if (id == 7)
        {
            return _Missing;
        }

        return new Order(id);
    }

    private sealed record Order(int Id);
}

internal sealed record ResultJsonOrder(int Id);

internal sealed record ResultJsonEnvelope(Result<ResultJsonOrder> Outcome);

[JsonSerializable(typeof(Result<ResultJsonOrder>))]
[JsonSerializable(typeof(ResultJsonEnvelope))]
internal sealed partial class ResultTestsJsonContext : JsonSerializerContext;
