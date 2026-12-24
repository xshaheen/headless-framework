// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json.Nodes;
using Headless;
using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

/// <summary>
/// An application derives its own typed failures from the framework's status-mapped exceptions, so its code can catch
/// them by name, and the API exception handler answers them exactly as it answers the framework type, with no
/// exception handler of the application's own.
/// </summary>
public sealed class AppDefinedExceptionMappingTests : TestBase
{
    private const string _LogOnlyMessage = "LOG-ONLY-MESSAGE-XYZ";

    [Fact]
    public async Task should_map_an_app_defined_conflict_to_the_same_409_body_as_conflict_exception()
    {
        // given
        var error = new ErrorDescriptor("order_already_shipped", "The order has already shipped.");

        // when
        var (derivedStatus, derivedBody, derivedRaw) = await _SendAsync(() =>
            throw new OrderAlreadyShippedException(error)
        );
        var (baseStatus, baseBody, _) = await _SendAsync(() => throw new ConflictException(error));

        // then
        derivedStatus.Should().Be(HttpStatusCode.Conflict);
        baseStatus.Should().Be(HttpStatusCode.Conflict);
        JsonNode.DeepEquals(derivedBody, baseBody).Should().BeTrue($"{derivedBody} should equal {baseBody}");
        derivedBody["errors"]!.ToJsonString().Should().Contain("order_already_shipped");
        derivedRaw.Should().NotContain(_LogOnlyMessage);
    }

    [Theory]
    [InlineData("forbidden", HttpStatusCode.Forbidden)]
    [InlineData("unauthorized", HttpStatusCode.Unauthorized)]
    [InlineData("too_many_requests", HttpStatusCode.TooManyRequests)]
    [InlineData("not_found", HttpStatusCode.NotFound)]
    public async Task should_map_an_app_defined_failure_to_the_same_body_as_its_framework_exception(
        string kind,
        HttpStatusCode expectedStatus
    )
    {
        // given
        var error = new ErrorDescriptor($"app_{kind}", "Refused by the application.");
        (Action Derived, Action Framework) endpoints = kind switch
        {
            "forbidden" => (() => throw new AppForbiddenException(error), () => throw new ForbiddenException(error)),
            "unauthorized" => (
                () => throw new AppUnauthorizedException(error),
                () => throw new UnauthorizedException(error)
            ),
            "too_many_requests" => (
                () => throw new AppTooManyRequestsException(error),
                () => throw new TooManyRequestsException(TimeSpan.FromSeconds(30), error)
            ),
            "not_found" => (
                () => throw new AppEntityNotFoundException(),
                () => throw new EntityNotFoundException("Account", "42")
            ),
            _ => throw new InvalidOperationException($"unknown kind {kind}"),
        };

        // when
        var (derivedStatus, derivedBody, derivedRaw) = await _SendAsync(endpoints.Derived);
        var (frameworkStatus, frameworkBody, _) = await _SendAsync(endpoints.Framework);

        // then
        derivedStatus.Should().Be(expectedStatus);
        frameworkStatus.Should().Be(expectedStatus);
        JsonNode.DeepEquals(derivedBody, frameworkBody).Should().BeTrue($"{derivedBody} should equal {frameworkBody}");
        derivedRaw.Should().NotContain(_LogOnlyMessage);
    }

    [Theory]
    [InlineData("precondition_failed", HttpStatusCode.PreconditionFailed)]
    [InlineData("too_many_requests", HttpStatusCode.TooManyRequests)]
    [InlineData("service_unavailable", HttpStatusCode.ServiceUnavailable)]
    public async Task should_write_the_same_status_body_and_headers_for_a_result_and_its_exception_on_mvc_and_minimal_api(
        string kind,
        HttpStatusCode expectedStatus
    )
    {
        await _AssertSameResponseAsync(expectedStatus, $"throw/{kind}", $"minimal/{kind}", $"mvc/{kind}");
    }

    [Theory]
    [InlineData("not_found", HttpStatusCode.NotFound)]
    [InlineData("validation", HttpStatusCode.UnprocessableEntity)]
    [InlineData("conflict", HttpStatusCode.Conflict)]
    [InlineData("forbidden", HttpStatusCode.Forbidden)]
    [InlineData("unauthorized", HttpStatusCode.Unauthorized)]
    [InlineData("precondition_failed", HttpStatusCode.PreconditionFailed)]
    [InlineData("too_many_requests", HttpStatusCode.TooManyRequests)]
    [InlineData("service_unavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("service_unavailable_retry", HttpStatusCode.ServiceUnavailable)]
    [InlineData("app_mapped", HttpStatusCode.PaymentRequired)]
    [InlineData("app_mapped_gateway", HttpStatusCode.BadGateway)]
    [InlineData("app_unmapped", HttpStatusCode.Conflict)]
    public async Task should_answer_an_error_the_same_way_when_it_is_returned_or_thrown_from_its_result(
        string kind,
        HttpStatusCode expectedStatus
    )
    {
        await _AssertSameResponseAsync(expectedStatus, $"unwrap/{kind}", $"minimal/{kind}", $"mvc/{kind}");
    }

    private async Task _AssertSameResponseAsync(HttpStatusCode expectedStatus, params string[] routes)
    {
        // given
        await using var app = await _CreateParityAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        JsonNode? expectedBody = null;
        TimeSpan? expectedRetryAfter = null;

        foreach (var route in routes)
        {
            // when
            using var response = await client.GetAsync($"/parity/{route}", AbortToken);

            // then
            var body = await _NormalizedJsonAsync(response);
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (string.Equals(route, routes[0], StringComparison.Ordinal))
            {
                expectedBody = body;
                expectedRetryAfter = retryAfter;
            }

            response.StatusCode.Should().Be(expectedStatus, route);
            JsonNode.DeepEquals(body, expectedBody).Should().BeTrue($"{route}: {body} should equal {expectedBody}");
            retryAfter.Should().Be(expectedRetryAfter, route);

            // ASP.NET Core's exception middleware marks every thrown error no-store; a returned one leaves caching to the
            // endpoint, except a 503, which must never be cached.
            if (expectedStatus is HttpStatusCode.ServiceUnavailable)
            {
                response.Headers.CacheControl!.NoStore.Should().BeTrue(route);
            }
        }
    }

    private async Task<JsonNode> _NormalizedJsonAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync(AbortToken);
        var body = JsonNode.Parse(raw)!;
        body.AsObject().Remove("traceId").Should().BeTrue();
        body.AsObject().Remove("timestamp").Should().BeTrue();
        body.AsObject().Remove("instance").Should().BeTrue();
        return body;
    }

    private async Task<WebApplication> _CreateParityAppAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails(problems =>
        {
            problems.MapError<CardDeclinedError>(StatusCodes.Status402PaymentRequired);
            problems.MapError<CarrierFailedError>(StatusCodes.Status502BadGateway);
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(ResultParityController).Assembly);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapControllers();
        app.MapGet("/parity/throw/{kind}", (string kind) =>
        {
            throw kind switch
            {
                "precondition_failed" => new PreconditionFailedException(),
                "too_many_requests" => new TooManyRequestsException(
                    TimeSpan.FromSeconds(15),
                    new ErrorDescriptor("app:rate_limit", "Slow down.")
                ),
                "service_unavailable" => new ServiceUnavailableException(
                    "Store down.",
                    new ErrorDescriptor("app:store_down", "Try later.")
                ),
                _ => new InvalidOperationException(kind),
            };
        });
        app.MapGet("/parity/minimal/{kind}", (string kind) => ResultParityController.BuildResult(kind).ToHttpResult());
        app.MapGet("/parity/unwrap/{kind}", (string kind) =>
        {
            ResultParityController.BuildResult(kind).GetValueOrThrow();
        });

        await app.StartAsync(AbortToken);
        return app;
    }

    private async Task<(HttpStatusCode Status, JsonNode Body, string Raw)> _SendAsync(Action endpoint)
    {
        await using var app = await _CreateAppAsync(endpoint);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.GetAsync("/throw", AbortToken);

        var raw = await response.Content.ReadAsStringAsync(AbortToken);
        var body = JsonNode.Parse(raw)!;
        // The trace id and timestamp differ per request, so they are the fields the two bodies cannot share.
        body.AsObject().Remove("traceId").Should().BeTrue();
        body.AsObject().Remove("timestamp").Should().BeTrue();
        return (response.StatusCode, body, raw);
    }

    private async Task<WebApplication> _CreateAppAsync(Action endpoint)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();

        var app = builder.Build();

        app.UseExceptionHandler();
        app.MapGet("/throw", () =>
        {
            endpoint();
            return Results.Ok();
        });

        await app.StartAsync(AbortToken);
        return app;
    }

    // An application's own conflict family, caught by type in its code and answered as a 409 by the framework.
    private abstract class OrderRefusedException(ErrorDescriptor error, string message)
        : ConflictException(message, [error]);

    private sealed class OrderAlreadyShippedException(ErrorDescriptor error)
        : OrderRefusedException(error, _LogOnlyMessage);

    private sealed class AppForbiddenException(ErrorDescriptor error) : ForbiddenException(_LogOnlyMessage, error);

    private sealed class AppUnauthorizedException(ErrorDescriptor error)
        : UnauthorizedException(_LogOnlyMessage, error);

    private sealed class AppTooManyRequestsException(ErrorDescriptor error)
        : TooManyRequestsException(_LogOnlyMessage, TimeSpan.FromSeconds(30), error);

    private sealed class AppEntityNotFoundException() : EntityNotFoundException(_LogOnlyMessage, "Account", "42");
}

[ApiController]
[Route("parity/mvc")]
public sealed class ResultParityController(IProblemDetailsCreator creator) : ControllerBase
{
    [HttpGet("{kind}")]
    public ApiActionResult<Success> Get(string kind) => BuildResult(kind).ToActionResult(this, creator);

    internal static Result<Success> BuildResult(string kind) =>
        kind switch
        {
            "not_found" => Error.NotFound("Order", 7),
            "validation" => ValidationError.FromFields(("email", "Email is required.")),
            "conflict" => Error.Conflict("order:closed", "The order is closed."),
            "forbidden" => Error.Forbidden(new ErrorDescriptor("order:not_owner", "Only the owner can do this.")),
            "unauthorized" => Error.Unauthorized("Your session expired.", "app:session_expired"),
            "precondition_failed" => Error.PreconditionFailed(),
            "too_many_requests" => Error.TooManyRequests(
                TimeSpan.FromSeconds(15),
                new ErrorDescriptor("app:rate_limit", "Slow down.")
            ),
            "service_unavailable" => Error.ServiceUnavailable(new ErrorDescriptor("app:store_down", "Try later.")),
            "service_unavailable_retry" => Error.ServiceUnavailable(
                new ErrorDescriptor("app:store_down", "Try later."),
                TimeSpan.FromSeconds(20)
            ),
            "app_mapped" => new CardDeclinedError(),
            "app_mapped_gateway" => new CarrierFailedError(),
            "app_unmapped" => new OrderLockedError(),
            _ => throw new InvalidOperationException(kind),
        };
}

internal sealed record CardDeclinedError : CustomError
{
    public override string Code => "billing:card_declined";

    public override string Message => "The card was declined.";
}

internal sealed record CarrierFailedError : CustomError
{
    public override string Code => "shipping:carrier_failed";

    public override string Message => "The carrier did not answer.";
}

internal sealed record OrderLockedError : CustomError
{
    public override string Code => "order:locked";

    public override string Message => "Another user is editing the order.";
}
