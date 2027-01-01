// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.Json;
using Headless.Messaging.RequestReply;
using Headless.Primitives;
using Headless.Testing.Tests;

#pragma warning disable xUnit1045 // The rows are error object graphs; these theories do not need per-row enumeration in Test Explorer.

namespace Tests.RequestReply;

/// <summary>An error crosses the wire as the same kind of error, and a body that is not one is never read as one.</summary>
public sealed class ReplyErrorTests : TestBase
{
    public static TheoryData<Error> Errors =>
        [
            new InvalidRequestError("c:invalid", "m"),
            new NotFoundError("c:not_found", "m"),
            new UnauthenticatedError("c:unauthenticated", "m"),
            new ForbiddenError("c:forbidden", "m"),
            new ConflictError("c:conflict", "m"),
            new PreconditionFailedError("c:precondition", "m"),
            new RateLimitedError("c:rate", "m", TimeSpan.FromSeconds(7)) { Limit = 10, WindowSeconds = 60 },
            new UnavailableError("c:unavailable", "m") { RetryAfter = TimeSpan.FromSeconds(3) },
            new ValidationError("c:validation", "m"),
        ];

    [Theory]
    [MemberData(nameof(Errors))]
    public void should_keep_the_kind_and_the_members_of_every_error(Error error)
    {
        ReplyProtocol.ReadError(ReplyProtocol.WriteError(error)).Should().BeOfType(error.GetType()).And.Be(error);
    }

    [Fact]
    public void should_cover_every_kind_of_error()
    {
        // The compiler checks the switch that writes a kind; only this checks that a new kind is also read back.
        var kinds = typeof(Error).Assembly.GetTypes().Where(static type => type.BaseType == typeof(Error));

        Errors.Select(static row => row.Data.GetType()).Should().BeEquivalentTo(kinds);
    }

    [Fact]
    public void should_keep_the_fields_of_a_validation_error()
    {
        // given
        var error = new ValidationError(
            new Dictionary<string, IReadOnlyList<ValidationError>>(StringComparer.Ordinal)
            {
                ["sku"] =
                [
                    new ValidationError("c:required", "Required."),
                    new ValidationError("c:short", "Too short."),
                ],
                ["quantity"] = [new ValidationError("c:range", "Out of range.")],
            }
        );

        // when
        var read = ReplyProtocol.ReadError(ReplyProtocol.WriteError(error));

        // then
        var errors = read.Should().BeOfType<ValidationError>().Subject.Errors;
        errors.Keys.Should().BeEquivalentTo("sku", "quantity");
        errors["sku"].Select(static rule => rule.Code).Should().Equal("c:required", "c:short");
        errors["quantity"].Should().ContainSingle().Which.Message.Should().Be("Out of range.");
    }

    [Fact]
    public void should_read_scalar_parameters_as_net_values()
    {
        // given
        var error = new ConflictError("c:conflict", "m")
        {
            Params = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["text"] = "a",
                ["int"] = 3,
                ["long"] = 5_000_000_000L,
                ["decimal"] = 1.25m,
                ["flag"] = true,
                ["none"] = null,
                ["list"] = new[] { 1, 2 },
            },
        };

        // when
        var read = ReplyProtocol.ReadError(ReplyProtocol.WriteError(error))!.Params!;

        // then
        read["text"].Should().Be("a");
        read["int"].Should().Be(3);
        read["long"].Should().Be(5_000_000_000L);
        read["decimal"].Should().Be(1.25m);
        read["flag"].Should().Be(true);
        read["none"].Should().BeNull();
        read["list"].Should().BeOfType<JsonElement>().Which.GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void should_read_an_application_error_as_the_kind_it_derives_from()
    {
        // given
        var error = new CarrierFailedError("acme") { RetryAfter = TimeSpan.FromSeconds(3) };

        // when
        var read = ReplyProtocol.ReadError(ReplyProtocol.WriteError(error));

        // then
        var expected = new UnavailableError("shipping:carrier_failed", "The carrier did not answer.")
        {
            RetryAfter = TimeSpan.FromSeconds(3),
        };
        read.Should().Be(expected);
        read!.Params.Should().ContainKey("carrier").WhoseValue.Should().Be("acme");
    }

    [Fact]
    public void should_strip_line_breaks_and_bound_the_texts()
    {
        // given
        var error = new ConflictError("c:conflict\nforged", new string('m', 5000));

        // when
        var read = ReplyProtocol.ReadError(ReplyProtocol.WriteError(error))!;

        // then
        read.Code.Should().NotContain("\n");
        read.Message.Length.Should().BeLessThanOrEqualTo(1024);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"code":"c","message":"m"}""")]
    [InlineData("""{"kind":"rate_limited","code":"c","message":"m","limit":0}""")]
    [InlineData("""{"kind":"validation","code":"c","message":"m","fields":{"sku":[]}}""")]
    [InlineData("""{"kind":"validation","code":"c","message":"m","fields":{"sku":null}}""")]
    [InlineData("""{"kind":"validation","code":"c","message":"m","fields":{"sku":[null]}}""")]
    [InlineData(
        """{"kind":"validation","code":"c","message":"m","fields":{"sku":[{"kind":"conflict","code":"c","message":"m"}]}}"""
    )]
    public void should_refuse_a_body_that_does_not_describe_an_error(string body)
    {
        ReplyProtocol.ReadError(Encoding.UTF8.GetBytes(body)).Should().BeNull();
    }

    private sealed record CarrierFailedError(string Carrier)
        : UnavailableError("shipping:carrier_failed", "The carrier did not answer.", ("carrier", Carrier));
}
