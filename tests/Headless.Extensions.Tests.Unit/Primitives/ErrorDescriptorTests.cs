// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ErrorDescriptorTests
{
    [Fact]
    public void should_accept_a_parameter_tuple_without_chaining()
    {
        var descriptor = new ErrorDescriptor("user:duplicate_email", "Email already exists", ("email", "a@b.com"));

        descriptor
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("email", "a@b.com"));
    }

    [Fact]
    public void should_accept_multiple_parameter_tuples()
    {
        var descriptor = new ErrorDescriptor(
            "user:conflict",
            "User conflicts with existing data",
            ("email", "a@b.com"),
            ("tenantId", 42)
        );

        descriptor
            .Params.Should()
            .BeEquivalentTo(
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["email"] = "a@b.com", ["tenantId"] = 42 }
            );
    }

    [Fact]
    public void should_snapshot_span_parameters_and_overwrite_duplicate_keys_case_insensitively()
    {
        (string Key, object? Value)[] parameters = [("email", "first@b.com"), ("EMAIL", "last@b.com")];

        var descriptor = new ErrorDescriptor("user:duplicate_email", "Email already exists", parameters.AsSpan());
        parameters[1] = ("changed", "changed@b.com");

        descriptor
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("email", "last@b.com"));
    }

    [Fact]
    public void should_store_param_keys_camel_case_from_every_entry_point()
    {
        var fromDictionary = new ErrorDescriptor(
            "g:minimum_length",
            "Too short",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["MinLength"] = 8 }
        );
        var fromTuples = new ErrorDescriptor("g:minimum_length", "Too short", ("PropertyName", "Password"));
        var chained = new ErrorDescriptor("g:minimum_length", "Too short")
            .WithParam("TotalLength", 1)
            .WithParams(new Dictionary<string, object?>(StringComparer.Ordinal) { ["MaxLength"] = -1 });

        fromDictionary.Params.Should().ContainKey("minLength");
        fromTuples.Params.Should().ContainKey("propertyName");
        chained.Params!.Keys.Should().BeEquivalentTo("totalLength", "maxLength");
        fromDictionary.Params!["MinLength"].Should().Be(8, "lookups still ignore case");
    }

    [Fact]
    public void should_return_new_instance_on_with_param_and_with_params_without_mutating_original()
    {
        var original = new ErrorDescriptor("order:cancelled", "Order is cancelled.");
        var withOne = original.WithParam("orderId", 10);
        var withMany = withOne.WithParams(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["OrderId"] = 20, ["Reason"] = "timeout" }
        );
        var unchanged = withMany.WithParams(new Dictionary<string, object?>(StringComparer.Ordinal));

        original.Params.Should().BeNull();
        withOne.Should().NotBeSameAs(original);
        withOne.Params.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("orderId", 10));

        withMany.Should().NotBeSameAs(withOne);
        withMany.Params.Should().HaveCount(2);
        withMany.Params!["orderId"].Should().Be(20);
        withMany.Params!["reason"].Should().Be("timeout");
        withOne.Params!["orderId"].Should().Be(10);

        unchanged.Should().BeSameAs(withMany);
    }

    [Fact]
    public void should_serialize_params_only_when_set()
    {
        var options = JsonSerializerOptions.Web;

        JsonSerializer
            .Serialize(new ErrorDescriptor("order:closed", "Closed."), options)
            .Should()
            .Be("""{"code":"order:closed","message":"Closed."}""");
        JsonSerializer
            .Serialize(new ErrorDescriptor("order:closed", "Closed.", ("orderId", 7)), options)
            .Should()
            .Be("""{"code":"order:closed","message":"Closed.","params":{"orderId":7}}""");
    }
}
