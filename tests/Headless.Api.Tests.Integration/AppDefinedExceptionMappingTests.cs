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
        var (baseStatus, baseBody, _) = await _SendAsync(() => throw Error.Conflict(error));

        // then
        derivedStatus.Should().Be(HttpStatusCode.Conflict);
        baseStatus.Should().Be(HttpStatusCode.Conflict);
        JsonNode.DeepEquals(derivedBody, baseBody).Should().BeTrue($"{derivedBody} should equal {baseBody}");
        ((string?)derivedBody["error"]!["code"]).Should().Be("order_already_shipped");
        derivedRaw.Should().NotContain(_LogOnlyMessage);
    }

    [Theory]
    [InlineData("forbidden", HttpStatusCode.Forbidden)]
    [InlineData("unauthenticated", HttpStatusCode.Unauthorized)]
    [InlineData("rate_limited", HttpStatusCode.TooManyRequests)]
    [InlineData("not_found", HttpStatusCode.NotFound)]
    [InlineData("precondition_failed", HttpStatusCode.PreconditionFailed)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("validation", HttpStatusCode.UnprocessableEntity)]
    [InlineData("custom", HttpStatusCode.Conflict)]
    [InlineData("other_base", HttpStatusCode.ServiceUnavailable)]
    public async Task should_map_an_app_defined_failure_to_the_same_body_as_its_framework_exception(
        string kind,
        HttpStatusCode expectedStatus
    )
    {
        // given
        var error = new ErrorDescriptor($"app_{kind}", "Refused by the application.");
        (Action Derived, Action Framework) endpoints = kind switch
        {
            "forbidden" => (() => throw new AppForbiddenException(error), () => throw Error.Forbidden(error)),
            "unauthenticated" => (
                () => throw new AppUnauthenticatedException(error),
                () => throw Error.Unauthenticated(error)
            ),
            "rate_limited" => (
                () => throw new AppRateLimitedException(error),
                () => throw Error.RateLimited(TimeSpan.FromSeconds(30), error)
            ),
            "not_found" => (() => throw new AppNotFoundException(), () => throw Error.NotFound("Account", "42")),
            "precondition_failed" => (
                () => throw new AppPreconditionFailedException(error),
                () => throw Error.PreconditionFailed(error)
            ),
            "unavailable" => (() => throw new AppUnavailableException(error), () => throw Error.Unavailable(error)),
            "validation" => (
                () => throw new AppValidationFailedException(),
                () => throw Error.Validation(("email", "Email is required."))
            ),
            "custom" => (() => throw new AppOrderLockedException(), () => throw new OrderLockedError()),
            // A type that already has a base class of its own joins through the interface.
            "other_base" => (() => throw new AppStoreTimeoutException(error), () => throw Error.Unavailable(error)),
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
    [InlineData("not_found", HttpStatusCode.NotFound)]
    [InlineData("validation", HttpStatusCode.UnprocessableEntity)]
    [InlineData("conflict", HttpStatusCode.Conflict)]
    [InlineData("forbidden", HttpStatusCode.Forbidden)]
    [InlineData("unauthenticated", HttpStatusCode.Unauthorized)]
    [InlineData("precondition_failed", HttpStatusCode.PreconditionFailed)]
    [InlineData("rate_limited", HttpStatusCode.TooManyRequests)]
    [InlineData("unavailable", HttpStatusCode.ServiceUnavailable)]
    [InlineData("unavailable_retry", HttpStatusCode.ServiceUnavailable)]
    [InlineData("app_mapped", HttpStatusCode.PaymentRequired)]
    [InlineData("app_mapped_gateway", HttpStatusCode.BadGateway)]
    [InlineData("app_unmapped", HttpStatusCode.Conflict)]
    public async Task should_answer_an_error_the_same_way_when_it_is_returned_or_thrown_from_its_result(
        string kind,
        HttpStatusCode expectedStatus
    )
    {
        // given
        string[] routes = [$"unwrap/{kind}", $"minimal/{kind}", $"minimal/error/{kind}", $"mvc/{kind}"];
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

    // The bodies a client reads. The unwrapped route answers the same ones, which the parity test above proves.
    public static TheoryData<string, string> Bodies =>
        new()
        {
            {
                "unauthenticated",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                  "title": "unauthorized",
                  "status": 401,
                  "detail": "Your session expired.",
                  "error": { "code": "app:session_expired", "message": "Your session expired." }
                }
                """
            },
            {
                "unauthenticated_default",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                  "title": "unauthorized",
                  "status": 401,
                  "detail": "You must be authenticated to access this resource.",
                  "error": { "code": "g:unauthenticated", "message": "You must be authenticated to access this resource." }
                }
                """
            },
            {
                "forbidden",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.4",
                  "title": "forbidden",
                  "status": 403,
                  "detail": "Only the owner can do this.",
                  "error": { "code": "order:not_owner", "message": "Only the owner can do this." }
                }
                """
            },
            {
                "not_found",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                  "title": "entity-not-found",
                  "status": 404,
                  "detail": "The requested resource was not found.",
                  "error": { "code": "g:not_found", "message": "The requested resource was not found." }
                }
                """
            },
            {
                "conflict",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                  "title": "conflict-request",
                  "status": 409,
                  "detail": "The order is closed.",
                  "error": { "code": "order:closed", "message": "The order is closed." }
                }
                """
            },
            {
                "conflict_params",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                  "title": "conflict-request",
                  "status": 409,
                  "detail": "Only 3 are left.",
                  "error": { "code": "order:out_of_stock", "message": "Only 3 are left.", "params": { "available": 3 } }
                }
                """
            },
            {
                "precondition_failed",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.13",
                  "title": "precondition-failed",
                  "status": 412,
                  "detail": "The resource no longer matches the precondition the request sent. Read it again, then retry.",
                  "error": { "code": "g:precondition_failed", "message": "The resource no longer matches the precondition the request sent. Read it again, then retry." }
                }
                """
            },
            {
                "validation",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc4918#section-11.2",
                  "title": "validation-problem",
                  "status": 422,
                  "detail": "One or more validation errors occurred.",
                  "errors": { "email": [{ "code": "g:validation_failed", "message": "Email is required." }] }
                }
                """
            },
            {
                "rate_limited",
                """
                {
                  "title": "too-many-requests",
                  "status": 429,
                  "detail": "Slow down.",
                  "retryAfter": 15,
                  "error": { "code": "app:rate_limit", "message": "Slow down." }
                }
                """
            },
            {
                "unavailable",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                  "title": "service-unavailable",
                  "status": 503,
                  "detail": "Try later.",
                  "error": { "code": "app:store_down", "message": "Try later." }
                }
                """
            },
            {
                "unavailable_default",
                """
                {
                  "type": "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                  "title": "service-unavailable",
                  "status": 503,
                  "detail": "The service is temporarily unavailable. Try again later.",
                  "error": { "code": "g:unavailable", "message": "The service is temporarily unavailable. Try again later." }
                }
                """
            },
        };

    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task should_write_one_error_shape_for_every_kind_when_returned_from_mvc_and_minimal_api(
        string kind,
        string expectedBody
    )
    {
        // given
        await using var app = await _CreateParityAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var expected = JsonNode.Parse(expectedBody);

        foreach (var host in new[] { "minimal", "mvc" })
        {
            // when
            using var response = await client.GetAsync($"/parity/{host}/{kind}", AbortToken);

            // then
            var body = await _NormalizedJsonAsync(response);
            body.AsObject().Remove("buildNumber").Should().BeTrue();
            body.AsObject().Remove("commitNumber").Should().BeTrue();
            ((int)response.StatusCode).Should().Be((int)expected!["status"]!, host);
            JsonNode.DeepEquals(body, expected).Should().BeTrue($"{host}: {body} should equal {expected}");
        }
    }

    [Theory]
    [InlineData("minimal/success", HttpStatusCode.NoContent, null)]
    [InlineData("mvc/success", HttpStatusCode.NoContent, null)]
    [InlineData("minimal/accepted/success", HttpStatusCode.Accepted, "/orders/7")]
    [InlineData("mvc/accepted/success", HttpStatusCode.Accepted, "/orders/7")]
    public async Task should_answer_a_result_with_no_value_without_a_body(
        string route,
        HttpStatusCode expectedStatus,
        string? expectedLocation
    )
    {
        // given
        await using var app = await _CreateParityAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // when
        using var response = await client.GetAsync($"/parity/{route}", AbortToken);

        // then
        response.StatusCode.Should().Be(expectedStatus);
        var location = response.Headers.Location?.OriginalString;
        location.Should().Be(expectedLocation);
        response.Content.Headers.ContentType.Should().BeNull();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().BeEmpty();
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
        app.MapGet("/parity/minimal/{kind}", (string kind) => ResultParityController.BuildResult(kind).ToHttpResult());
        app.MapGet("/parity/minimal/error/{kind}", (string kind) =>
            ResultParityController.BuildResult(kind).TryGetError(out var error)
                ? error.ToHttpResult()
                : throw new InvalidOperationException($"{kind} has no error")
        );
        app.MapGet("/parity/minimal/accepted/{kind}", (string kind) =>
            ResultParityController.BuildResult(kind).ToAcceptedHttpResult("/orders/7")
        );
        app.MapGet("/parity/unwrap/{kind}", (string kind) =>
        {
            ResultParityController.BuildResult(kind).ThrowIfFailed();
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
        : ConflictException(Error.Conflict(error), message);

    private sealed class OrderAlreadyShippedException(ErrorDescriptor error)
        : OrderRefusedException(error, _LogOnlyMessage);

    private sealed class AppForbiddenException(ErrorDescriptor error)
        : ForbiddenException(Error.Forbidden(error), _LogOnlyMessage);

    private sealed class AppUnauthenticatedException(ErrorDescriptor error)
        : UnauthenticatedException(Error.Unauthenticated(error), _LogOnlyMessage);

    private sealed class AppRateLimitedException(ErrorDescriptor error)
        : RateLimitedException(Error.RateLimited(TimeSpan.FromSeconds(30), error), _LogOnlyMessage);

    private sealed class AppNotFoundException() : NotFoundException(Error.NotFound("Account", "42"), _LogOnlyMessage);

    private sealed class AppPreconditionFailedException(ErrorDescriptor error)
        : PreconditionFailedException(Error.PreconditionFailed(error), _LogOnlyMessage);

    private sealed class AppUnavailableException(ErrorDescriptor error)
        : UnavailableException(Error.Unavailable(error), _LogOnlyMessage);

    private sealed class AppValidationFailedException()
        : ValidationFailedException(Error.Validation(("email", "Email is required.")), _LogOnlyMessage);

    private sealed class AppOrderLockedException() : ErrorException(new OrderLockedError(), _LogOnlyMessage);

    private sealed class AppStoreTimeoutException(ErrorDescriptor error) : TimeoutException(_LogOnlyMessage), IHasError
    {
        public Error Error { get; } = Error.Unavailable(error);
    }
}

[ApiController]
[Route("parity/mvc")]
public sealed class ResultParityController(IProblemDetailsCreator creator) : ControllerBase
{
    [HttpGet("{kind}")]
    public ApiActionResult Get(string kind) => BuildResult(kind).ToActionResult(this, creator);

    [HttpGet("accepted/{kind}")]
    public ApiAcceptedActionResult GetAccepted(string kind) =>
        BuildResult(kind).ToAcceptedActionResult(this, creator, "/orders/7");

    internal static Result BuildResult(string kind) =>
        kind switch
        {
            "success" => Result.Success,
            "not_found" => Error.NotFound("Order", 7),
            "validation" => ValidationError.FromFields(("email", "Email is required.")),
            "conflict" => Error.Conflict("order:closed", "The order is closed."),
            "conflict_params" => Error.Conflict(
                new ErrorDescriptor("order:out_of_stock", "Only 3 are left.", ("available", 3))
            ),
            "forbidden" => Error.Forbidden(new ErrorDescriptor("order:not_owner", "Only the owner can do this.")),
            "unauthenticated" => Error.Unauthenticated("Your session expired.", "app:session_expired"),
            "unauthenticated_default" => Error.Unauthenticated(),
            "precondition_failed" => Error.PreconditionFailed(),
            "rate_limited" => Error.RateLimited(
                TimeSpan.FromSeconds(15),
                new ErrorDescriptor("app:rate_limit", "Slow down.")
            ),
            "unavailable" => Error.Unavailable(new ErrorDescriptor("app:store_down", "Try later.")),
            "unavailable_default" => Error.Unavailable(),
            "unavailable_retry" => Error.Unavailable(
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
