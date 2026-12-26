// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Abstractions;

public sealed class ProblemDetailsCreatorTests : TestBase
{
    private static IHttpContextAccessor _CreateHttpContextAccessor(
        string path = "/api/test",
        string? traceIdentifier = null
    )
    {
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        var httpContext = new DefaultHttpContext { Request = { Path = path } };

        if (traceIdentifier is not null)
        {
            httpContext.TraceIdentifier = traceIdentifier;
        }

        httpContextAccessor.HttpContext.Returns(httpContext);
        return httpContextAccessor;
    }

    private static ProblemDetailsCreator _CreateCreator(
        TimeProvider? timeProvider = null,
        IBuildInformationAccessor? buildInfo = null,
        IHttpContextAccessor? httpContextAccessor = null,
        IOptions<ApiBehaviorOptions>? apiBehaviorOptions = null
    )
    {
        timeProvider ??= new FakeTimeProvider(new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero));

        if (buildInfo is null)
        {
            buildInfo = Substitute.For<IBuildInformationAccessor>();
            buildInfo.GetVersion().Returns("1.0.0");
            buildInfo.GetCommitNumber().Returns("abc123");
        }

        httpContextAccessor ??= _CreateHttpContextAccessor();

        apiBehaviorOptions ??= Options.Create(new ApiBehaviorOptions());

        return new ProblemDetailsCreator(
            timeProvider,
            buildInfo,
            httpContextAccessor,
            apiBehaviorOptions,
            NullErrorDescriptionLocalizer.Instance
        );
    }

    private static void _AssertNormalized(ProblemDetails problemDetails)
    {
        problemDetails.Extensions.Should().ContainKey("traceId");
        problemDetails.Extensions.Should().ContainKey("buildNumber");
        problemDetails.Extensions.Should().ContainKey("commitNumber");
        problemDetails.Extensions.Should().ContainKey("timestamp");
    }

    #region Factory Methods

    public static TheoryData<string, int, string, string?> DefaultSingleErrorFactories =>
        new()
        {
            {
                nameof(IProblemDetailsCreator.EndpointNotFound),
                StatusCodes.Status404NotFound,
                HeadlessProblemDetailsConstants.Titles.EndpointNotFound,
                null
            },
            {
                nameof(IProblemDetailsCreator.EntityNotFound),
                StatusCodes.Status404NotFound,
                HeadlessProblemDetailsConstants.Titles.EntityNotFound,
                ApiMessagesText.Problem.EntityNotFound()
            },
            {
                nameof(IProblemDetailsCreator.BadRequest),
                StatusCodes.Status400BadRequest,
                HeadlessProblemDetailsConstants.Titles.BadRequest,
                ApiMessagesText.Problem.BadRequest()
            },
            {
                nameof(IProblemDetailsCreator.Conflict),
                StatusCodes.Status409Conflict,
                HeadlessProblemDetailsConstants.Titles.Conflict,
                ApiMessagesText.Problem.Conflict()
            },
            {
                nameof(IProblemDetailsCreator.Forbidden),
                StatusCodes.Status403Forbidden,
                HeadlessProblemDetailsConstants.Titles.Forbidden,
                ApiMessagesText.Problem.Forbidden()
            },
            {
                nameof(IProblemDetailsCreator.Unauthorized),
                StatusCodes.Status401Unauthorized,
                HeadlessProblemDetailsConstants.Titles.Unauthorized,
                ApiMessagesText.Problem.Unauthorized()
            },
            {
                nameof(IProblemDetailsCreator.RequestTimeout),
                StatusCodes.Status408RequestTimeout,
                HeadlessProblemDetailsConstants.Titles.RequestTimeout,
                ApiMessagesText.Problem.RequestTimeout()
            },
            {
                nameof(IProblemDetailsCreator.PreconditionFailed),
                StatusCodes.Status412PreconditionFailed,
                HeadlessProblemDetailsConstants.Titles.PreconditionFailed,
                ApiMessagesText.General.PreconditionFailed()
            },
            {
                nameof(IProblemDetailsCreator.PreconditionRequired),
                StatusCodes.Status428PreconditionRequired,
                HeadlessProblemDetailsConstants.Titles.PreconditionRequired,
                ApiMessagesText.Problem.PreconditionRequired()
            },
            {
                nameof(IProblemDetailsCreator.NotImplemented),
                StatusCodes.Status501NotImplemented,
                HeadlessProblemDetailsConstants.Titles.NotImplemented,
                ApiMessagesText.Problem.NotImplemented()
            },
            {
                nameof(IProblemDetailsCreator.TooManyRequests),
                StatusCodes.Status429TooManyRequests,
                HeadlessProblemDetailsConstants.Titles.TooManyRequests,
                ApiMessagesText.Problem.TooManyRequests()
            },
            {
                nameof(IProblemDetailsCreator.ServiceUnavailable),
                StatusCodes.Status503ServiceUnavailable,
                HeadlessProblemDetailsConstants.Titles.ServiceUnavailable,
                ApiMessagesText.Problem.ServiceUnavailable()
            },
        };

    [Theory]
    [MemberData(nameof(DefaultSingleErrorFactories))]
    public void should_create_default_problem_details_for_single_error_factories(
        string factory,
        int expectedStatus,
        string expectedTitle,
        string? expectedDetail
    )
    {
        // given
        var creator = _CreateCreator();

        // when
        var result = factory switch
        {
            nameof(IProblemDetailsCreator.EndpointNotFound) => creator.EndpointNotFound(),
            nameof(IProblemDetailsCreator.EntityNotFound) => creator.EntityNotFound(),
            nameof(IProblemDetailsCreator.BadRequest) => creator.BadRequest(),
            nameof(IProblemDetailsCreator.Conflict) => creator.Conflict(),
            nameof(IProblemDetailsCreator.Forbidden) => creator.Forbidden(),
            nameof(IProblemDetailsCreator.Unauthorized) => creator.Unauthorized(),
            nameof(IProblemDetailsCreator.RequestTimeout) => creator.RequestTimeout(),
            nameof(IProblemDetailsCreator.PreconditionFailed) => creator.PreconditionFailed(),
            nameof(IProblemDetailsCreator.PreconditionRequired) => creator.PreconditionRequired(),
            nameof(IProblemDetailsCreator.NotImplemented) => creator.NotImplemented(),
            nameof(IProblemDetailsCreator.TooManyRequests) => creator.TooManyRequests(60),
            nameof(IProblemDetailsCreator.ServiceUnavailable) => creator.ServiceUnavailable(),
            _ => throw new ArgumentOutOfRangeException(nameof(factory), factory, message: null),
        };

        // then
        result.Status.Should().Be(expectedStatus);
        result.Title.Should().Be(expectedTitle);

        if (expectedDetail is not null)
        {
            result.Detail.Should().Be(expectedDetail);
        }

        result.Extensions.Should().NotContainKey("errors");

        if (_DefaultCode(expectedStatus) is { } code)
        {
            result.Extensions["error"].Should().Be(new ProblemDetailsError { Code = code, Message = result.Detail! });
        }
        else
        {
            result.Extensions.Should().NotContainKey("error", "no error kind answers this status by default");
        }

        _AssertNormalized(result);
    }

    // The code a client reads when the failure named none of its own, or null for a status no error kind answers.
    private static string? _DefaultCode(int status)
    {
        return status switch
        {
            StatusCodes.Status400BadRequest => "g:invalid_request",
            StatusCodes.Status401Unauthorized => "g:unauthenticated",
            StatusCodes.Status403Forbidden => "g:forbidden",
            StatusCodes.Status404NotFound => "g:not_found",
            StatusCodes.Status409Conflict => "g:conflict",
            StatusCodes.Status412PreconditionFailed => "g:precondition_failed",
            StatusCodes.Status429TooManyRequests => "g:rate_limited",
            StatusCodes.Status503ServiceUnavailable => "g:unavailable",
            _ => null,
        };
    }

    [Theory]
    [InlineData(StatusCodes.Status401Unauthorized)]
    [InlineData(StatusCodes.Status403Forbidden)]
    [InlineData(StatusCodes.Status404NotFound)]
    [InlineData(StatusCodes.Status409Conflict)]
    [InlineData(StatusCodes.Status412PreconditionFailed)]
    [InlineData(StatusCodes.Status429TooManyRequests)]
    [InlineData(StatusCodes.Status503ServiceUnavailable)]
    public void should_add_the_default_error_when_an_app_writes_a_problem_without_one(int status)
    {
        // given
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails { Status = status, Detail = "Order 7 is closed." };

        // when - twice, because a filter and the problem details service can both normalize one body
        creator.Normalize(problemDetails);
        creator.Normalize(problemDetails);

        // then
        problemDetails.Detail.Should().Be("Order 7 is closed.");
        problemDetails
            .Extensions["error"]
            .Should()
            .Be(new ProblemDetailsError { Code = _DefaultCode(status)!, Message = "Order 7 is closed." });
    }

    [Fact]
    public void should_keep_what_an_app_wrote_in_error_or_errors_when_normalizing()
    {
        // given
        var creator = _CreateCreator();
        var own = new { code = "billing:declined" };
        var ownList = new[] { "a", "b" };
        var single = new ProblemDetails { Status = 409, Extensions = { ["error"] = own } };
        var many = new ProblemDetails { Status = 409, Extensions = { ["errors"] = ownList } };

        // when
        creator.Normalize(single);
        creator.Normalize(many);

        // then
        single.Extensions["error"].Should().BeSameAs(own);
        many.Extensions["errors"].Should().BeSameAs(ownList);
        many.Extensions.Should().NotContainKey("error", "a body carries one of the two");
    }

    [Fact]
    public void should_include_request_path_in_endpoint_not_found()
    {
        // given
        var creator = _CreateCreator(httpContextAccessor: _CreateHttpContextAccessor("/api/users/123"));

        // when
        var result = creator.EndpointNotFound();

        // then
        result.Detail.Should().Contain("/api/users/123");
    }

    [Fact]
    public void should_include_retry_after_when_supplied_and_omit_when_service_unavailable_has_none()
    {
        // given
        var creator = _CreateCreator();

        // when
        var tooMany = creator.TooManyRequests(120);
        var unavailableWithoutDuration = creator.ServiceUnavailable();
        var unavailableWithDuration = creator.ServiceUnavailable(30);

        // then - an absent key, not a zero, so a client cannot read a promise the server never made
        tooMany.Extensions.Should().ContainKey("retryAfter").WhoseValue.Should().Be(120);
        tooMany.Extensions.Should().NotContainKey("limit").And.NotContainKey("windowSeconds");
        unavailableWithoutDuration.Extensions.Should().NotContainKey("retryAfter");
        unavailableWithDuration.Extensions.Should().ContainKey("retryAfter").WhoseValue.Should().Be(30);
    }

    [Fact]
    public void should_include_optional_quota_metadata_on_too_many_requests_only_when_supplied()
    {
        // given
        var creator = _CreateCreator();

        // when
        var withBoth = creator.TooManyRequests(retryAfterSeconds: 17, limit: 5, windowSeconds: 60);
        var withLimitOnly = creator.TooManyRequests(retryAfterSeconds: 1, limit: 10);
        var withWindowOnly = creator.TooManyRequests(retryAfterSeconds: 30, windowSeconds: 300);

        // then
        withBoth.Extensions.Should().ContainKey("limit").WhoseValue.Should().Be(5);
        withBoth.Extensions.Should().ContainKey("windowSeconds").WhoseValue.Should().Be(60);

        withLimitOnly.Extensions.Should().ContainKey("limit").WhoseValue.Should().Be(10);
        withLimitOnly.Extensions.Should().NotContainKey("windowSeconds");

        withWindowOnly.Extensions.Should().NotContainKey("limit");
        withWindowOnly.Extensions.Should().ContainKey("windowSeconds").WhoseValue.Should().Be(300);
    }

    [Theory]
    [InlineData(0, 60, "limit")]
    [InlineData(-5, 60, "limit")]
    [InlineData(5, 0, "windowSeconds")]
    [InlineData(5, -1, "windowSeconds")]
    public void should_reject_non_positive_quota_metadata_in_too_many_requests(
        int limit,
        int windowSeconds,
        string expectedParam
    )
    {
        // given
        var creator = _CreateCreator();

        // when
        var act = () => creator.TooManyRequests(retryAfterSeconds: 10, limit: limit, windowSeconds: windowSeconds);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(expectedParam);
    }

    [Fact]
    public void should_create_unprocessable_entity_with_422_and_field_errors()
    {
        // given
        var creator = _CreateCreator();
        var errors = new Dictionary<string, IReadOnlyList<ValidationError>>(StringComparer.Ordinal)
        {
            ["Email"] = [new ValidationError("app:invalid_email", "Invalid email")],
            ["Age"] = [new ValidationError("app:positive", "Must be positive", ("min", 1))],
        };

        // when
        var result = creator.UnprocessableEntity(errors);

        // then
        result.Status.Should().Be(StatusCodes.Status422UnprocessableEntity);
        result.Title.Should().Be(HeadlessProblemDetailsConstants.Titles.UnprocessableEntity);
        result.Detail.Should().Be(ApiMessagesText.Problem.UnprocessableEntity());
        result
            .Extensions.Should()
            .ContainKey("errors")
            .WhoseValue.Should()
            .BeEquivalentTo(
                errors.ToDictionary(x => x.Key, x => x.Value.Select(ProblemDetailsError.From), StringComparer.Ordinal)
            );
        _AssertNormalized(result);
    }

    [Theory]
    [InlineData(
        nameof(IProblemDetailsCreator.EndpointNotFound),
        StatusCodes.Status404NotFound,
        HeadlessProblemDetailsConstants.Titles.EndpointNotFound
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.EntityNotFound),
        StatusCodes.Status404NotFound,
        HeadlessProblemDetailsConstants.Titles.EntityNotFound
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.BadRequest),
        StatusCodes.Status400BadRequest,
        HeadlessProblemDetailsConstants.Titles.BadRequest
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.Conflict),
        StatusCodes.Status409Conflict,
        HeadlessProblemDetailsConstants.Titles.Conflict
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.Forbidden),
        StatusCodes.Status403Forbidden,
        HeadlessProblemDetailsConstants.Titles.Forbidden
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.Unauthorized),
        StatusCodes.Status401Unauthorized,
        HeadlessProblemDetailsConstants.Titles.Unauthorized
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.RequestTimeout),
        StatusCodes.Status408RequestTimeout,
        HeadlessProblemDetailsConstants.Titles.RequestTimeout
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.PreconditionFailed),
        StatusCodes.Status412PreconditionFailed,
        HeadlessProblemDetailsConstants.Titles.PreconditionFailed
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.PreconditionRequired),
        StatusCodes.Status428PreconditionRequired,
        HeadlessProblemDetailsConstants.Titles.PreconditionRequired
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.NotImplemented),
        StatusCodes.Status501NotImplemented,
        HeadlessProblemDetailsConstants.Titles.NotImplemented
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.TooManyRequests),
        StatusCodes.Status429TooManyRequests,
        HeadlessProblemDetailsConstants.Titles.TooManyRequests
    )]
    [InlineData(
        nameof(IProblemDetailsCreator.ServiceUnavailable),
        StatusCodes.Status503ServiceUnavailable,
        HeadlessProblemDetailsConstants.Titles.ServiceUnavailable
    )]
    public void should_use_supplied_detail_and_error_in_single_error_factories(
        string factory,
        int expectedStatus,
        string expectedTitle
    )
    {
        // given
        var creator = _CreateCreator();
        const string detail = "Caller supplied detail.";
        var error = new ConflictError("custom-code", "custom description");

        // when
        var result = factory switch
        {
            nameof(IProblemDetailsCreator.EndpointNotFound) => creator.EndpointNotFound(detail, error),
            nameof(IProblemDetailsCreator.EntityNotFound) => creator.EntityNotFound(detail, error),
            nameof(IProblemDetailsCreator.BadRequest) => creator.BadRequest(detail, error),
            nameof(IProblemDetailsCreator.Conflict) => creator.Conflict(detail, error),
            nameof(IProblemDetailsCreator.Forbidden) => creator.Forbidden(detail, error),
            nameof(IProblemDetailsCreator.Unauthorized) => creator.Unauthorized(detail, error),
            nameof(IProblemDetailsCreator.RequestTimeout) => creator.RequestTimeout(detail, error),
            nameof(IProblemDetailsCreator.PreconditionFailed) => creator.PreconditionFailed(detail, error),
            nameof(IProblemDetailsCreator.PreconditionRequired) => creator.PreconditionRequired(detail, error),
            nameof(IProblemDetailsCreator.NotImplemented) => creator.NotImplemented(detail, error),
            nameof(IProblemDetailsCreator.TooManyRequests) => creator.TooManyRequests(60, detail, error),
            nameof(IProblemDetailsCreator.ServiceUnavailable) => creator.ServiceUnavailable(30, detail, error),
            _ => throw new ArgumentOutOfRangeException(nameof(factory), factory, message: null),
        };

        // then
        result.Status.Should().Be(expectedStatus);
        result.Title.Should().Be(expectedTitle);
        result.Detail.Should().Be(detail);
        result.Extensions.Should().ContainKey("error").WhoseValue.Should().Be(ProblemDetailsError.From(error));
        result.Extensions.Should().NotContainKey("errors");
        _AssertNormalized(result);
    }

    [Theory]
    [MemberData(nameof(DefaultSingleErrorFactories))]
    public void should_promote_error_message_into_detail_when_detail_is_omitted(
        string factory,
        int expectedStatus,
        string expectedTitle,
        string? _
    )
    {
        // given
        var creator = _CreateCreator();
        var error = new ConflictError("app:reason", "Specific failure reason.");

        // when
        var result = factory switch
        {
            nameof(IProblemDetailsCreator.EndpointNotFound) => creator.EndpointNotFound(error: error),
            nameof(IProblemDetailsCreator.EntityNotFound) => creator.EntityNotFound(error: error),
            nameof(IProblemDetailsCreator.BadRequest) => creator.BadRequest(error: error),
            nameof(IProblemDetailsCreator.Conflict) => creator.Conflict(error: error),
            nameof(IProblemDetailsCreator.Forbidden) => creator.Forbidden(error: error),
            nameof(IProblemDetailsCreator.Unauthorized) => creator.Unauthorized(error: error),
            nameof(IProblemDetailsCreator.RequestTimeout) => creator.RequestTimeout(error: error),
            nameof(IProblemDetailsCreator.PreconditionFailed) => creator.PreconditionFailed(error: error),
            nameof(IProblemDetailsCreator.PreconditionRequired) => creator.PreconditionRequired(error: error),
            nameof(IProblemDetailsCreator.NotImplemented) => creator.NotImplemented(error: error),
            nameof(IProblemDetailsCreator.TooManyRequests) => creator.TooManyRequests(60, error: error),
            nameof(IProblemDetailsCreator.ServiceUnavailable) => creator.ServiceUnavailable(30, error: error),
            _ => throw new ArgumentOutOfRangeException(nameof(factory), factory, message: null),
        };

        // then
        result.Status.Should().Be(expectedStatus);
        result.Title.Should().Be(expectedTitle);
        result.Detail.Should().Be(error.Message);
        result.Extensions.Should().ContainKey("error").WhoseValue.Should().Be(ProblemDetailsError.From(error));
        _AssertNormalized(result);
    }

    #endregion

    #region Normalize Tests

    [Fact]
    public void should_add_trace_id_from_activity()
    {
        // given
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails { Status = 400 };
        using var activity = new Activity("test-activity");
        activity.Start();

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Extensions.Should().ContainKey("traceId").WhoseValue.Should().Be(activity.Id);
    }

    [Fact]
    public void should_add_trace_id_from_http_context_when_no_activity()
    {
        // given - ensure no activity is running
        Activity.Current?.Stop();
        var creator = _CreateCreator(
            httpContextAccessor: _CreateHttpContextAccessor(traceIdentifier: "http-trace-123")
        );
        var problemDetails = new ProblemDetails { Status = 400 };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Extensions.Should().ContainKey("traceId").WhoseValue.Should().Be("http-trace-123");
    }

    [Fact]
    public void should_populate_build_commit_timestamp_and_instance_during_normalize()
    {
        // given
        var buildInfo = Substitute.For<IBuildInformationAccessor>();
        buildInfo.GetVersion().Returns("2.5.0");
        buildInfo.GetCommitNumber().Returns("def456");
        var fixedTime = new DateTimeOffset(2024, 6, 15, 10, 30, 0, TimeSpan.Zero);
        var creator = _CreateCreator(
            timeProvider: new FakeTimeProvider(fixedTime),
            buildInfo: buildInfo,
            httpContextAccessor: _CreateHttpContextAccessor("/api/orders/42")
        );
        var problemDetails = new ProblemDetails { Status = 400 };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Extensions.Should().ContainKey("buildNumber").WhoseValue.Should().Be("2.5.0");
        problemDetails.Extensions.Should().ContainKey("commitNumber").WhoseValue.Should().Be("def456");
        problemDetails.Extensions.Should().ContainKey("timestamp").WhoseValue.Should().Be(fixedTime.ToString("O"));
        problemDetails.Instance.Should().Be("/api/orders/42");
    }

    [Fact]
    public void should_set_internal_error_title_for_500()
    {
        // given
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails { Status = 500, Title = "Some other title" };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Title.Should().Be(HeadlessProblemDetailsConstants.Titles.InternalError);
        problemDetails.Detail.Should().Be(ApiMessagesText.Problem.InternalError());
    }

    [Fact]
    public void should_not_overwrite_existing_trace_id()
    {
        // given
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails { Status = 400, Extensions = { ["traceId"] = "existing-trace-id" } };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Extensions["traceId"].Should().Be("existing-trace-id");
    }

    public static TheoryData<int, string, string, string> BackfilledStatuses =>
        new()
        {
            {
                StatusCodes.Status408RequestTimeout,
                HeadlessProblemDetailsConstants.Titles.RequestTimeout,
                HeadlessProblemDetailsConstants.Types.RequestTimeout,
                ApiMessagesText.Problem.RequestTimeout()
            },
            {
                StatusCodes.Status412PreconditionFailed,
                HeadlessProblemDetailsConstants.Titles.PreconditionFailed,
                HeadlessProblemDetailsConstants.Types.PreconditionFailed,
                ApiMessagesText.General.PreconditionFailed()
            },
            {
                StatusCodes.Status413PayloadTooLarge,
                HeadlessProblemDetailsConstants.Titles.PayloadTooLarge,
                HeadlessProblemDetailsConstants.Types.PayloadTooLarge,
                ApiMessagesText.Problem.PayloadTooLarge()
            },
            {
                StatusCodes.Status428PreconditionRequired,
                HeadlessProblemDetailsConstants.Titles.PreconditionRequired,
                HeadlessProblemDetailsConstants.Types.PreconditionRequired,
                ApiMessagesText.Problem.PreconditionRequired()
            },
            {
                StatusCodes.Status501NotImplemented,
                HeadlessProblemDetailsConstants.Titles.NotImplemented,
                HeadlessProblemDetailsConstants.Types.NotImplemented,
                ApiMessagesText.Problem.NotImplemented()
            },
        };

    [Theory]
    [MemberData(nameof(BackfilledStatuses))]
    public void should_backfill_title_type_and_detail_when_unset(
        int status,
        string expectedTitle,
        string expectedType,
        string expectedDetail
    )
    {
        // given - bare status codes absent from ASP.NET Core's default ClientErrorMapping
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails { Status = status };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Title.Should().Be(expectedTitle);
        problemDetails.Type.Should().Be(expectedType);
        problemDetails.Detail.Should().Be(expectedDetail);
    }

    [Theory]
    [MemberData(nameof(BackfilledStatuses))]
    public void should_backfill_the_framework_title_and_type_when_mvc_maps_the_status(
        int status,
        string expectedTitle,
        string expectedType,
        string expectedDetail
    )
    {
        // given - with MVC registered, ApiBehaviorOptions maps 413 (and others) in ASP.NET Core's own wording
        using var services = new ServiceCollection().AddControllers().Services.BuildServiceProvider();
        var creator = _CreateCreator(apiBehaviorOptions: services.GetRequiredService<IOptions<ApiBehaviorOptions>>());
        var problemDetails = new ProblemDetails { Status = status };

        // when
        creator.Normalize(problemDetails);

        // then - the same shape an app without MVC writes
        problemDetails.Title.Should().Be(expectedTitle);
        problemDetails.Type.Should().Be(expectedType);
        problemDetails.Detail.Should().Be(expectedDetail);
    }

    [Theory]
    [InlineData(StatusCodes.Status408RequestTimeout)]
    [InlineData(StatusCodes.Status412PreconditionFailed)]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status428PreconditionRequired)]
    [InlineData(StatusCodes.Status501NotImplemented)]
    public void should_preserve_existing_title_type_and_detail_for_backfilled_statuses(int status)
    {
        // given - caller-supplied fields must not be overwritten by Normalize
        var creator = _CreateCreator();
        var problemDetails = new ProblemDetails
        {
            Status = status,
            Title = "custom-title",
            Type = "custom-type",
            Detail = "custom-detail",
        };

        // when
        creator.Normalize(problemDetails);

        // then
        problemDetails.Title.Should().Be("custom-title");
        problemDetails.Type.Should().Be("custom-type");
        problemDetails.Detail.Should().Be("custom-detail");
    }

    public static TheoryData<ProblemDetails> ValidationProblems()
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["size"] = ["Too large."] };

        return
        [
            new HttpValidationProblemDetails(errors) { Status = StatusCodes.Status400BadRequest },
            new ValidationProblemDetails(errors) { Status = StatusCodes.Status400BadRequest },
        ];
    }

    [Theory]
    [MemberData(nameof(ValidationProblems), DisableDiscoveryEnumeration = true)]
    public void should_add_no_default_error_when_a_validation_problem_reports_its_fields(ProblemDetails problemDetails)
    {
        // when
        _CreateCreator().Normalize(problemDetails);

        // then
        problemDetails.Extensions.Should().NotContainKey("error");
        problemDetails.Detail.Should().BeNull();
    }

    #endregion
}
