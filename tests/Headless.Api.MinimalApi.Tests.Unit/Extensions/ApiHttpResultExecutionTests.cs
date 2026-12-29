// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Extensions;

public sealed class ApiHttpResultExecutionTests : TestBase
{
    [Fact]
    public async Task should_write_the_value_as_200_json_on_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = ((Result<Item>)new Item("a1", "Pen")).ToHttpResult();

        // when
        await result.ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("name").GetString().Should().Be("Pen");
    }

    [Fact]
    public async Task should_build_the_problem_from_the_request_services_on_failure()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = Result<Item>.Failure(new ConflictError("item:taken", "The item is taken.")).ToHttpResult();

        // when
        await result.ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status409Conflict);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("item:taken");
    }

    [Fact]
    public async Task should_write_the_forbidden_reason_as_the_problem_detail()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = Result<Item>.Failure(Error.Forbidden("item:locked", "Only owners can edit.")).ToHttpResult();

        // when
        await result.ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("detail").GetString().Should().Be("Only owners can edit.");
    }

    [Fact]
    public async Task should_write_204_for_a_unit_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await Result.Success.ToHttpResult().ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        httpContext.Response.Body.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_write_the_problem_for_a_unit_failure()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await Result
            .Failure(Error.NotFound("item:not_found", "The item does not exist."))
            .ToHttpResult()
            .ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task should_throw_when_a_failure_executes_without_a_registered_creator()
    {
        // given
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = Result.Failure(Error.Conflict("Taken.")).ToHttpResult();

        // when
        var action = () => result.ExecuteAsync(httpContext);

        // then
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IProblemDetailsCreator*");
    }

    #region Created

    [Fact]
    public async Task should_write_201_with_location_and_value_on_created_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = ((Result<Item>)new Item("a1", "Pen")).ToCreatedHttpResult(item => $"/items/{item.Id}");

        // when
        await result.ExecuteAsync(httpContext);

        // then
        result.Location.Should().Be("/items/a1");
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status201Created);
        ((IValueHttpResult)result).Value.Should().Be(new Item("a1", "Pen"));
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        httpContext.Response.Headers.Location.ToString().Should().Be("/items/a1");
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("id").GetString().Should().Be("a1");
    }

    [Fact]
    public async Task should_not_build_a_location_for_a_created_failure()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var locationCalls = 0;

        // when
        var result = Result<Item>
            .Failure(new NotFoundError("item:not_found", "The item does not exist."))
            .ToCreatedHttpResult(item =>
            {
                locationCalls++;
                return $"/items/{item.Id}";
            });
        await result.ExecuteAsync(httpContext);

        // then
        locationCalls.Should().Be(0);
        result.Location.Should().BeNull();
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        ((IValueHttpResult)result).Value.Should().BeNull();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        httpContext.Response.Headers.Location.Should().BeEmpty();
    }

    [Fact]
    public void should_reject_a_null_location_and_a_default_result_for_created()
    {
        // when
        var nullLocation = () => ((Result<Item>)new Item("a1", "Pen")).ToCreatedHttpResult(null!);
        var defaultResult = () => default(Result<Item>).ToCreatedHttpResult(item => item.Id);

        // then
        nullLocation.Should().Throw<ArgumentNullException>();
        defaultResult.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_publish_only_the_201_response_for_created_results()
    {
        // given
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/items"),
            order: 0
        );

        // when
        _ = RequestDelegateFactory.Create(
            (Func<ApiCreatedHttpResult<Item>>)_CreatedEndpoint,
            new RequestDelegateFactoryOptions { EndpointBuilder = builder }
        );

        // then
        var responses = builder.Metadata.OfType<IProducesResponseTypeMetadata>().ToList();
        responses.Select(response => response.StatusCode).Should().Equal([201]);
        responses.Single(response => response.StatusCode == 201).Type.Should().Be<Item>();
    }

    #endregion

    #region Accepted

    [Fact]
    public async Task should_write_202_with_the_value_and_no_location_on_accepted_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = ((Result<Item>)new Item("j1", "Export")).ToAcceptedHttpResult();

        // when
        await result.ExecuteAsync(httpContext);

        // then
        result.Location.Should().BeNull();
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status202Accepted);
        ((IValueHttpResult)result).Value.Should().Be(new Item("j1", "Export"));
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        httpContext.Response.Headers.Location.Should().BeEmpty();
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("id").GetString().Should().Be("j1");
    }

    [Fact]
    public async Task should_write_202_with_location_on_accepted_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = ((Result<Item>)new Item("j1", "Export")).ToAcceptedHttpResult(item => $"/jobs/{item.Id}");

        // when
        await result.ExecuteAsync(httpContext);

        // then
        result.Location.Should().Be("/jobs/j1");
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        httpContext.Response.Headers.Location.ToString().Should().Be("/jobs/j1");
    }

    [Fact]
    public async Task should_not_build_a_location_for_an_accepted_failure()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var locationCalls = 0;

        // when
        var result = Result<Item>
            .Failure(new ConflictError("job:busy", "Busy."))
            .ToAcceptedHttpResult(item =>
            {
                locationCalls++;
                return $"/jobs/{item.Id}";
            });
        await result.ExecuteAsync(httpContext);

        // then
        locationCalls.Should().Be(0);
        result.Location.Should().BeNull();
        ((IValueHttpResult)result).Value.Should().BeNull();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        httpContext.Response.Headers.Location.Should().BeEmpty();
    }

    [Fact]
    public async Task should_write_a_bodyless_202_for_a_unit_accepted_success()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var bareContext = MinimalApiTestHost.CreateHttpContext(services);
        var locatedContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await Result.Success.ToAcceptedHttpResult().ExecuteAsync(bareContext);
        var located = Result.Success.ToAcceptedHttpResult("/jobs/j1");
        await located.ExecuteAsync(locatedContext);

        // then
        bareContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        bareContext.Response.Body.Length.Should().Be(0);
        bareContext.Response.Headers.Location.Should().BeEmpty();
        located.Location.Should().Be("/jobs/j1");
        locatedContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        locatedContext.Response.Body.Length.Should().Be(0);
        locatedContext.Response.Headers.Location.ToString().Should().Be("/jobs/j1");
    }

    [Fact]
    public async Task should_write_the_problem_and_no_location_for_a_unit_accepted_failure()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        var result = Result
            .Failure(Error.NotFound("job:not_found", "The job does not exist."))
            .ToAcceptedHttpResult("/jobs/j1");

        // when
        await result.ExecuteAsync(httpContext);

        // then
        result.Location.Should().BeNull();
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        httpContext.Response.Headers.Location.Should().BeEmpty();
    }

    [Fact]
    public void should_reject_a_null_location_and_a_default_result_for_accepted()
    {
        // when
        var nullLocation = () => ((Result<Item>)new Item("j1", "Export")).ToAcceptedHttpResult(null!);
        var nullUnitLocation = () => Result.Success.ToAcceptedHttpResult((string)null!);
        var defaultResult = () => default(Result<Item>).ToAcceptedHttpResult();
        var defaultUnitResult = () => default(Result).ToAcceptedHttpResult();

        // then
        nullLocation.Should().Throw<ArgumentNullException>();
        nullUnitLocation.Should().Throw<ArgumentNullException>();
        defaultResult.Should().Throw<InvalidOperationException>();
        defaultUnitResult.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_publish_only_the_202_response_for_accepted_results()
    {
        // given
        var valued = new RouteEndpointBuilder(static _ => Task.CompletedTask, RoutePatternFactory.Parse("/jobs"), 0);
        var unit = new RouteEndpointBuilder(static _ => Task.CompletedTask, RoutePatternFactory.Parse("/jobs"), 0);

        // when
        _ = RequestDelegateFactory.Create(
            (Func<ApiAcceptedHttpResult<Item>>)_AcceptedEndpoint,
            new RequestDelegateFactoryOptions { EndpointBuilder = valued }
        );
        _ = RequestDelegateFactory.Create(
            (Func<ApiAcceptedHttpResult>)_AcceptedUnitEndpoint,
            new RequestDelegateFactoryOptions { EndpointBuilder = unit }
        );

        // then
        var valuedResponse = valued.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Subject;
        valuedResponse.StatusCode.Should().Be(202);
        valuedResponse.Type.Should().Be<Item>();
        var unitResponse = unit.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Subject;
        unitResponse.StatusCode.Should().Be(202);
        unitResponse.Type.Should().Be(typeof(void));
    }

    #endregion

    [Fact]
    public void should_report_the_status_each_error_kind_executes_with()
    {
        // given
        Error[] errors =
        [
            new NotFoundError("item:not_found", "The item does not exist."),
            ValidationError.FromFields(("name", "Name is required")),
            new ForbiddenError("item:locked", "Locked."),
            Error.Unauthenticated(),
            Error.PreconditionFailed(),
            Error.RateLimited(TimeSpan.FromSeconds(5)),
            Error.Unavailable(),
            new ConflictError("item:taken", "Taken."),
            new QuotaExceededError(),
        ];

        // when
        var statuses = errors.Select(error => ((IStatusCodeHttpResult)error.ToHttpResult()).StatusCode);
        var resultStatuses = errors.Select(error =>
            ((IStatusCodeHttpResult)Result.Failure(error).ToHttpResult()).StatusCode
        );

        // then - an error the framework does not know reports no status before it executes: the application may map
        // it to another status, and only the request's services can say which
        statuses.Should().Equal(404, 422, 403, 401, 412, 429, 503, 409, null);
        resultStatuses.Should().Equal(statuses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_write_retry_after_and_cache_control_headers_for_429_and_503(bool returnsTheError)
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var rateLimitedContext = MinimalApiTestHost.CreateHttpContext(services);
        var unavailableContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await convert(Error.RateLimited(TimeSpan.FromSeconds(15))).ExecuteAsync(rateLimitedContext);
        await convert(Error.Unavailable()).ExecuteAsync(unavailableContext);

        // then
        rateLimitedContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        rateLimitedContext.Response.Headers.RetryAfter.ToString().Should().Be("15");
        rateLimitedContext.Response.Headers.CacheControl.Should().BeEmpty();

        unavailableContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        unavailableContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        unavailableContext.Response.Headers.RetryAfter.Should().BeEmpty();

        IResult convert(Error error) => returnsTheError ? error.ToHttpResult() : Result.Failure(error).ToHttpResult();
    }

    [Theory]
    [InlineData(true, StatusCodes.Status200OK)]
    [InlineData(false, StatusCodes.Status404NotFound)]
    public async Task should_execute_a_returned_error_as_a_case_of_a_results_union(bool exists, int expectedStatus)
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await getItem().ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(expectedStatus);

        Results<Ok<Item>, ApiErrorHttpResult> getItem() =>
            exists
                ? TypedResults.Ok(new Item("a1", "Pen"))
                : Error.NotFound("item:not_found", "The item does not exist.").ToHttpResult();
    }

    [Fact]
    public void should_reject_a_null_error()
    {
        var action = () => ((Error)null!).ToHttpResult();

        action.Should().Throw<ArgumentNullException>().WithParameterName("error");
    }

    [Fact]
    public void should_report_the_error_of_every_converted_failure()
    {
        // given
        var error = Error.Conflict("Taken.");
        var failure = Result<Item>.Failure(error);

        object[] converted =
        [
            error.ToHttpResult(),
            Result.Failure(error).ToHttpResult(),
            Result.Failure(error).ToAcceptedHttpResult(),
            failure.ToHttpResult(),
            failure.ToCreatedHttpResult(item => item.Id),
            failure.ToAcceptedHttpResult(),
        ];

        // when & then - code that receives any value, such as a transaction runner, sees the failure
        foreach (var value in converted)
        {
            var outcome = value.Should().BeAssignableTo<IResultOutcome>().Subject;
            outcome.IsSuccess.Should().BeFalse();
            outcome.TryGetError(out var reported).Should().BeTrue();
            reported.Should().BeSameAs(error);
        }
    }

    [Fact]
    public void should_report_no_error_for_every_converted_success()
    {
        // given
        var success = (Result<Item>)new Item("a1", "Pen");

        object[] converted =
        [
            Result.Success.ToHttpResult(),
            Result.Success.ToAcceptedHttpResult(),
            success.ToHttpResult(),
            success.ToCreatedHttpResult(item => item.Id),
            success.ToAcceptedHttpResult(),
        ];

        // when & then
        foreach (var value in converted)
        {
            var outcome = value.Should().BeAssignableTo<IResultOutcome>().Subject;
            outcome.IsSuccess.Should().BeTrue();
            outcome.TryGetError(out var reported).Should().BeFalse();
            reported.Should().BeNull();
        }
    }

    [Fact]
    public void should_reuse_one_instance_for_a_success_that_carries_nothing()
    {
        Result.Success.ToHttpResult().Should().BeSameAs(Result.Success.ToHttpResult());
        Result.Success.ToAcceptedHttpResult().Should().BeSameAs(Result.Success.ToAcceptedHttpResult());
    }

    [Fact]
    public async Task should_answer_an_error_the_application_mapped_with_its_status_and_descriptor()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices(services =>
            services.AddHeadlessProblemDetails(problems =>
                problems.MapError<QuotaExceededError>(StatusCodes.Status429TooManyRequests)
            )
        );
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await Result.Failure(new QuotaExceededError()).ToHttpResult().ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status429TooManyRequests);
        body.GetProperty("detail").GetString().Should().Be("The monthly quota is used up.");
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("item:quota_exceeded");
    }

    [Fact]
    public async Task should_keep_answering_409_for_an_error_no_mapping_covers()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        // when
        await Result.Failure(new QuotaExceededError()).ToHttpResult().ExecuteAsync(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    private sealed record QuotaExceededError() : CustomError("item:quota_exceeded", "The monthly quota is used up.");

    private static ApiCreatedHttpResult<Item> _CreatedEndpoint() => throw new NotSupportedException();

    private static ApiAcceptedHttpResult<Item> _AcceptedEndpoint() => throw new NotSupportedException();

    private static ApiAcceptedHttpResult _AcceptedUnitEndpoint() => throw new NotSupportedException();

    public sealed record Item(string Id, string Name);
}
