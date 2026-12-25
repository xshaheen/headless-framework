// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Extensions;

public sealed class ResultMvcExtensionsTests : TestBase
{
    // PopulateMetadata ignores the method; any method stands in for the action.
    private static readonly MethodInfo _ActionMethod = ((Func<ApiActionResult<Success>?>)_Action).Method;

    #region OpenAPI metadata

    [Theory]
    [InlineData("valued", StatusCodes.Status200OK, true, "application/json")]
    [InlineData("unit", StatusCodes.Status204NoContent, false, "")]
    [InlineData("created", StatusCodes.Status201Created, true, null)]
    [InlineData("accepted-valued", StatusCodes.Status202Accepted, true, null)]
    [InlineData("accepted-unit", StatusCodes.Status202Accepted, false, null)]
    public void should_publish_only_the_success_response_metadata(
        string kind,
        int expectedStatus,
        bool hasValue,
        string? expectedContentType
    )
    {
        // given
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/"),
            order: 0
        );

        // when
        switch (kind)
        {
            case "valued":
                ApiActionResult<string>.PopulateMetadata(_ActionMethod, builder);
                break;
            case "unit":
                ApiActionResult<Success>.PopulateMetadata(_ActionMethod, builder);
                break;
            case "created":
                ApiCreatedActionResult<string>.PopulateMetadata(_ActionMethod, builder);
                break;
            case "accepted-valued":
                ApiAcceptedActionResult<string>.PopulateMetadata(_ActionMethod, builder);
                break;
            case "accepted-unit":
                ApiAcceptedActionResult<Success>.PopulateMetadata(_ActionMethod, builder);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, message: null);
        }

        // then
        var response = builder.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Subject;
        response.StatusCode.Should().Be(expectedStatus);
        response.Type.Should().Be(hasValue ? typeof(string) : typeof(void));

        if (expectedContentType is "")
        {
            response.ContentTypes.Should().BeEmpty();
        }
        else if (expectedContentType is not null)
        {
            response.ContentTypes.Should().Equal(expectedContentType);
        }
    }

    #endregion

    #region Error description localization

    [Fact]
    public void should_apply_error_description_localizer_when_converting_errors()
    {
        // given
        var controller = _CreateController();
        var creator = _CreateLocalizingCreator(new OutOfStockLocalizer());
        var result = Result<string>.Failure(new ConflictError("app:out_of_stock", "Out of stock."));

        // when
        var actionResult = result.ToActionResult(controller, creator);

        // then
        var body = _AssertProblemResult<ConflictObjectResult>(actionResult.Result, StatusCodes.Status409Conflict);
        body.Extensions["errors"]
            .Should()
            .BeAssignableTo<IReadOnlyCollection<ErrorDescriptor>>()
            .Which.Should()
            .ContainSingle()
            .Which.Description.Should()
            .Be("نفدت الكمية");
    }

    #endregion

    #region Result<T> and Result<Success> Tests

    [Fact]
    public void should_return_ok_with_value_when_valued_result_succeeds()
    {
        // given
        const string expectedValue = "test-value";

        // when
        var actionResult = ((Result<string>)expectedValue).ToActionResult(
            _CreateController(),
            _CreateProblemDetailsCreator()
        );

        // then
        var okResult = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        okResult.Value.Should().Be(expectedValue);
        okResult.StatusCode.Should().Be(StatusCodes.Status200OK);
        ((IConvertToActionResult)actionResult).Convert().Should().BeSameAs(okResult);
    }

    [Fact]
    public void should_return_no_content_when_unit_result_succeeds()
    {
        // when
        var actionResult = ((Result<Success>)Result.Success).ToActionResult(
            _CreateController(),
            _CreateProblemDetailsCreator()
        );

        // then
        var noContentResult = actionResult.Result.Should().BeOfType<NoContentResult>().Subject;
        noContentResult.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        ((IConvertToActionResult)actionResult).Convert().Should().BeSameAs(noContentResult);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_return_problem_when_result_fails(bool hasValue)
    {
        // given
        var controller = _CreateController();
        var creator = _CreateProblemDetailsCreator();
        var error = new ConflictError("test:error", "Test error message");

        // when
        var innerResult = hasValue
            ? Result<string>.Failure(error).ToActionResult(controller, creator).Result
            : Result<Success>.Failure(error).ToActionResult(controller, creator).Result;

        // then
        _AssertProblemResult<ConflictObjectResult>(innerResult, StatusCodes.Status409Conflict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_throw_clear_error_when_mapping_default_result(bool hasValue)
    {
        // given
        var controller = _CreateController();
        var creator = _CreateProblemDetailsCreator();

        // when
        Action action = hasValue
            ? () => _ = default(Result<string>).ToActionResult(controller, creator)
            : () => _ = default(Result<Success>).ToActionResult(controller, creator);

        // then
        action.Should().Throw<InvalidOperationException>();
    }

    #endregion

    #region Created and Accepted

    [Fact]
    public void should_return_created_with_location_and_value_when_success()
    {
        // when
        var actionResult = ((Result<string>)"a1").ToCreatedActionResult(
            _CreateController(),
            _CreateProblemDetailsCreator(),
            id => $"/items/{id}"
        );

        // then
        var created = actionResult.Result.Should().BeOfType<CreatedResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.Location.Should().Be("/items/a1");
        created.Value.Should().Be("a1");
        ((IConvertToActionResult)actionResult).Convert().Should().BeSameAs(created);
    }

    [Fact]
    public void should_return_created_without_a_body_for_a_unit_success()
    {
        // when
        var actionResult = ((Result<Success>)Result.Success).ToCreatedActionResult(
            _CreateController(),
            _CreateProblemDetailsCreator(),
            _ => "/items/a1"
        );

        // then
        var created = actionResult.Result.Should().BeOfType<CreatedResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.Location.Should().Be("/items/a1");
        created.Value.Should().BeNull();
    }

    [Fact]
    public void should_not_build_a_location_when_created_fails()
    {
        // given
        var locationCalls = 0;

        // when
        var actionResult = Result<string>
            .Failure(new NotFoundError { Entity = "Item", Key = "a1" })
            .ToCreatedActionResult(_CreateController(), _CreateProblemDetailsCreator(), id =>
            {
                locationCalls++;
                return $"/items/{id}";
            });

        // then
        locationCalls.Should().Be(0);
        actionResult.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "/jobs/job-1")]
    [InlineData(false, null)]
    [InlineData(false, "/jobs/job-1")]
    public void should_return_accepted_for_valued_and_unit_success(bool hasValue, string? expectedLocation)
    {
        // given - a string value without a location factory must stay the body, not become Location
        var controller = _CreateController();
        var creator = _CreateProblemDetailsCreator();

        // when
        IActionResult? innerResult = (hasValue, expectedLocation) switch
        {
            (true, null) => ((Result<string>)"job-1").ToAcceptedActionResult(controller, creator).Result,
            (true, not null) => ((Result<string>)"job-1")
                .ToAcceptedActionResult(controller, creator, id => $"/jobs/{id}")
                .Result,
            (false, null) => ((Result<Success>)Result.Success).ToAcceptedActionResult(controller, creator).Result,
            (false, not null) => ((Result<Success>)Result.Success)
                .ToAcceptedActionResult(controller, creator, expectedLocation)
                .Result,
        };

        // then
        var accepted = innerResult.Should().BeOfType<AcceptedResult>().Subject;
        accepted.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        accepted.Value.Should().Be(hasValue ? "job-1" : null);
        accepted.Location.Should().Be(expectedLocation);
    }

    [Fact]
    public void should_return_problem_when_accepted_fails()
    {
        // given
        var controller = _CreateController();
        var creator = _CreateProblemDetailsCreator();
        var error = new ConflictError("job:busy", "Busy.");

        // when
        var valued = Result<string>.Failure(error).ToAcceptedActionResult(controller, creator);
        var unit = Result<Success>.Failure(error).ToAcceptedActionResult(controller, creator, "/jobs/x");

        // then
        valued.Result.Should().BeOfType<ConflictObjectResult>();
        unit.Result.Should().BeOfType<ConflictObjectResult>();
    }

    [Fact]
    public void should_reject_a_null_location_for_created_and_accepted()
    {
        // given
        var controller = _CreateController();
        var creator = _CreateProblemDetailsCreator();

        // when
        var created = () => ((Result<string>)"a1").ToCreatedActionResult(controller, creator, null!);
        var accepted = () =>
            ((Result<string>)"a1").ToAcceptedActionResult(controller, creator, (Func<string, string>)null!);
        var unit = () => ((Result<Success>)Result.Success).ToAcceptedActionResult(controller, creator, (string)null!);

        // then
        created.Should().Throw<ArgumentNullException>();
        accepted.Should().Throw<ArgumentNullException>();
        unit.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region Error Mapping Tests

    [Theory]
    [InlineData("not-found", StatusCodes.Status404NotFound)]
    [InlineData("validation", StatusCodes.Status422UnprocessableEntity)]
    [InlineData("forbidden", StatusCodes.Status403Forbidden)]
    [InlineData("unauthorized", StatusCodes.Status401Unauthorized)]
    [InlineData("precondition-failed", StatusCodes.Status412PreconditionFailed)]
    [InlineData("too-many-requests", StatusCodes.Status429TooManyRequests)]
    [InlineData("service-unavailable", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("conflict", StatusCodes.Status409Conflict)]
    [InlineData("unknown", StatusCodes.Status409Conflict)]
    public void should_map_error_to_expected_action_result_and_problem_details(string errorCase, int expectedStatus)
    {
        // given
        var (error, expectedResultType) = _CreateErrorCase(errorCase);

        // when
        var actionResult = error.ToActionResult(_CreateController(), _CreateProblemDetailsCreator());

        // then
        actionResult.Should().BeOfType(expectedResultType);
        var objectResult = (ObjectResult)actionResult;
        objectResult.StatusCode.Should().Be(expectedStatus);
        objectResult.Value.Should().BeOfType<ProblemDetails>().Which.Status.Should().Be(expectedStatus);
    }

    [Fact]
    public void should_apply_retry_after_and_cache_control_headers_when_mapping_429_and_503_errors()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var rateLimitedController = _CreateController();
        var unavailableController = _CreateController();

        // when
        _ = new TooManyRequestsError(TimeSpan.FromSeconds(12)).ToActionResult(rateLimitedController, creator);
        _ = new ServiceUnavailableError(descriptor: null, TimeSpan.FromSeconds(5)).ToActionResult(
            unavailableController,
            creator
        );

        // then
        rateLimitedController.HttpContext.Response.Headers.RetryAfter.ToString().Should().Be("12");
        rateLimitedController.HttpContext.Response.Headers.CacheControl.Should().BeEmpty();
        unavailableController.HttpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        unavailableController.HttpContext.Response.Headers.RetryAfter.ToString().Should().Be("5");
    }

    [Fact]
    public void should_pass_each_status_default_code_for_message_only_results()
    {
        // given - a client tells a 401, a 403, and a 409 apart by code alone
        var creator = _CreateProblemDetailsCreator();

        // when
        _ = Error.Unauthorized("Session expired").ToActionResult(_CreateController(), creator);
        _ = Error.Forbidden("Only owners can edit").ToActionResult(_CreateController(), creator);
        _ = Error.Conflict("Email already exists").ToActionResult(_CreateController(), creator);

        // then
        creator.Received(1).Unauthorized(error: Arg.Is<ErrorDescriptor>(e => e.Code == "g:unauthorized"));
        creator.Received(1).Forbidden(error: Arg.Is<ErrorDescriptor>(e => e.Code == "g:forbidden"));
        creator
            .Received(1)
            .Conflict(Arg.Is<IReadOnlyCollection<ErrorDescriptor>>(actual => actual.Single().Code == "g:conflict"));
    }

    [Fact]
    public void should_preserve_unauthorized_descriptor_when_mapping_to_401()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var descriptor = new ErrorDescriptor("auth:expired", "Session expired");

        // when
        _ = new UnauthorizedError(descriptor).ToActionResult(_CreateController(), creator);

        // then
        creator.Received(1).Unauthorized(error: descriptor);
    }

    [Fact]
    public void should_preserve_all_conflict_descriptors_when_mapping_to_409()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var errors = new[]
        {
            new ErrorDescriptor("user:duplicate_email", "Email already exists").WithParam("email", "a@b.com"),
            new ErrorDescriptor("user:duplicate_phone", "Phone already exists"),
        };

        // when
        _ = new ConflictError(errors).ToActionResult(_CreateController(), creator);

        // then
        creator
            .Received(1)
            .Conflict(Arg.Is<IReadOnlyCollection<ErrorDescriptor>>(actual => actual.SequenceEqual(errors)));
    }

    [Fact]
    public void should_map_an_error_the_application_mapped_with_its_status()
    {
        // given - the mappings come from the request's services, like the creator in a running app
        var services = new ServiceCollection();
        services.AddHeadlessProblemDetails(problems =>
            problems.MapError<QuotaError>(StatusCodes.Status429TooManyRequests)
        );
        var controller = new TestController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() },
            },
        };

        // when
        var actionResult = new QuotaError().ToActionResult(
            controller,
            _CreateLocalizingCreator(new OutOfStockLocalizer())
        );

        // then
        var problem = _AssertProblemResult<ObjectResult>(actionResult, StatusCodes.Status429TooManyRequests);
        problem.Detail.Should().Be("The quota is used up.");
    }

    private sealed record UnmappedError : CustomError
    {
        public override string Code => "custom:error";

        public override string Message => "Custom error message";
    }

    private sealed record QuotaError : CustomError
    {
        public override string Code => "app:quota";

        public override string Message => "The quota is used up.";
    }

    #endregion

    #region Helper Methods

    private static (Error Error, Type ExpectedResultType) _CreateErrorCase(string errorCase)
    {
        return errorCase switch
        {
            "not-found" => (new NotFoundError { Entity = "User", Key = "123" }, typeof(NotFoundObjectResult)),
            "validation" => (
                ValidationError.FromFields(("Name", "Name is required")),
                typeof(UnprocessableEntityObjectResult)
            ),
            "forbidden" => (
                new ForbiddenError(new ErrorDescriptor(CommonErrorCodes.Forbidden, "Access denied")),
                typeof(ObjectResult)
            ),
            "unauthorized" => (UnauthorizedError.Instance, typeof(UnauthorizedObjectResult)),
            "precondition-failed" => (PreconditionFailedError.Instance, typeof(ObjectResult)),
            "too-many-requests" => (new TooManyRequestsError(TimeSpan.FromSeconds(10)), typeof(ObjectResult)),
            "service-unavailable" => (ServiceUnavailableError.Instance, typeof(ObjectResult)),
            "conflict" => (new ConflictError("duplicate:email", "Email already exists"), typeof(ConflictObjectResult)),
            "unknown" => (new UnmappedError(), typeof(ConflictObjectResult)),
            _ => throw new ArgumentOutOfRangeException(nameof(errorCase), errorCase, message: null),
        };
    }

    private static ProblemDetails _AssertProblemResult<TResult>(IActionResult? actionResult, int expectedStatus)
        where TResult : ObjectResult
    {
        var objectResult = actionResult.Should().BeOfType<TResult>().Subject;
        objectResult.StatusCode.Should().Be(expectedStatus);
        return objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
    }

    private static IProblemDetailsCreator _CreateProblemDetailsCreator()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();

        creator
            .EntityNotFound()
            .Returns(new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = "Entity Not Found" });

        creator
            .UnprocessableEntity(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>>>())
            .Returns(ci => new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "Unprocessable Entity",
            });

        creator
            .Forbidden(error: Arg.Any<ErrorDescriptor>())
            .Returns(ci => new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Forbidden" });

        creator
            .Unauthorized(Arg.Any<string?>(), Arg.Any<ErrorDescriptor?>())
            .Returns(new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = "Unauthorized" });

        creator
            .PreconditionFailed(Arg.Any<string?>(), Arg.Any<ErrorDescriptor?>())
            .Returns(
                new ProblemDetails { Status = StatusCodes.Status412PreconditionFailed, Title = "precondition-failed" }
            );

        creator
            .TooManyRequests(
                Arg.Any<int>(),
                Arg.Any<string?>(),
                Arg.Any<ErrorDescriptor?>(),
                Arg.Any<int?>(),
                Arg.Any<int?>()
            )
            .Returns(new ProblemDetails { Status = StatusCodes.Status429TooManyRequests, Title = "too-many-requests" });

        creator
            .ServiceUnavailable(Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<ErrorDescriptor?>())
            .Returns(
                new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = "service-unavailable" }
            );

        creator
            .Conflict(Arg.Any<IReadOnlyCollection<ErrorDescriptor>>())
            .Returns(ci => new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = "Conflict" });

        return creator;
    }

    // Resolves the real creator through the public registration so the test also proves that a
    // localizer registered by the application replaces the framework's no-op default.
    private static IProblemDetailsCreator _CreateLocalizingCreator(IErrorDescriptionLocalizer localizer)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        services.AddHttpContextAccessor();
        services.AddSingleton(localizer);
        services.AddHeadlessProblemDetails();

        return services.BuildServiceProvider().GetRequiredService<IProblemDetailsCreator>();
    }

    private sealed class OutOfStockLocalizer : IErrorDescriptionLocalizer
    {
        public string? Localize(ErrorDescriptor error) =>
            string.Equals(error.Code, "app:out_of_stock", StringComparison.Ordinal) ? "نفدت الكمية" : null;
    }

    private static ApiActionResult<Success>? _Action() => null;

    private static TestController _CreateController()
    {
        var controller = new TestController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        return controller;
    }

    private sealed class TestController : ControllerBase;

    #endregion
}
