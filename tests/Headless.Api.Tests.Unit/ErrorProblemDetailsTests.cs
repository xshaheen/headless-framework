// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class ErrorProblemDetailsTests : TestBase
{
    [Fact]
    public void should_report_the_same_status_the_problem_body_carries_for_every_framework_error_kind()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        Error[] errors =
        [
            new NotFoundError { Entity = "Order", Key = "1" },
            ValidationError.FromFields(("name", "Name is required")),
            new ForbiddenError(new ErrorDescriptor("app:no_access", "No access.")),
            UnauthenticatedError.Instance,
            PreconditionFailedError.Instance,
            new RateLimitedError(TimeSpan.FromSeconds(10)),
            UnavailableError.Instance,
            new ConflictError("app:taken", "Taken."),
        ];

        foreach (var error in errors)
        {
            // when
            var status = ErrorProblemDetails.GetStatusCode(error);
            var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

            // then
            problem.Status.Should().Be(status, "the status of {0} must match its body", error.GetType().Name);
        }
    }

    [Fact]
    public void should_write_validation_fields_as_the_camel_case_paths_a_validator_failure_has()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        var error = Error.Validation(
            ("Name", "Name is required."),
            ("Lines[0].Quantity", "Quantity must be positive."),
            ("name", "Name is too short.")
        );

        // when
        var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

        // then
        var errors = problem
            .Extensions["errors"]
            .Should()
            .BeAssignableTo<IReadOnlyDictionary<string, IReadOnlyList<ProblemDetailsError>>>()
            .Subject;
        errors.Keys.Should().BeEquivalentTo("name", "lines[0].quantity");
        errors["name"].Select(x => x.Message).Should().Equal("Name is required.", "Name is too short.");
    }

    [Fact]
    public void should_title_an_application_error_mapped_to_404_as_a_missing_entity()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        var mappings = new HeadlessProblemDetailsOptions().MapError<BranchClosedError>(StatusCodes.Status404NotFound);

        // when
        var problem = ErrorProblemDetails.Create(new BranchClosedError(), creator, mappings);

        // then
        problem.Status.Should().Be(StatusCodes.Status404NotFound);
        problem.Title.Should().Be(HeadlessProblemDetailsConstants.Titles.EntityNotFound);
        problem.Detail.Should().Be("The branch is closed.");
    }

    [Fact]
    public void should_use_the_forbidden_error_description_as_the_detail()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        var error = new ForbiddenError(new ErrorDescriptor("app:no_access", "Only owners can archive."));

        // when
        var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

        // then
        problem.Status.Should().Be(StatusCodes.Status403Forbidden);
        problem.Detail.Should().Be("Only owners can archive.");
    }

    [Fact]
    public void should_use_the_localized_description_as_the_forbidden_detail()
    {
        // given
        var creator = _CreateCreator(new NoAccessLocalizer());
        var error = new ForbiddenError(new ErrorDescriptor("app:no_access", "Only owners can archive."));

        // when
        var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

        // then
        problem.Detail.Should().Be("المالك فقط يمكنه الأرشفة");
        problem.Extensions["error"].Should().BeOfType<ProblemDetailsError>().Which.Code.Should().Be("app:no_access");
    }

    [Fact]
    public void should_use_a_carried_unauthenticated_description_as_the_detail()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        var error = new UnauthenticatedError(new ErrorDescriptor("auth:expired", "Session expired."));

        // when
        var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

        // then
        problem.Status.Should().Be(StatusCodes.Status401Unauthorized);
        problem.Detail.Should().Be("Session expired.");
    }

    [Fact]
    public void should_keep_the_default_detail_for_an_unauthenticated_error_without_a_descriptor()
    {
        // given
        var creator = _CreateCreator(localizer: null);

        // when
        var problem = ErrorProblemDetails.Create(UnauthenticatedError.Instance, creator, mappings: null);

        // then
        problem.Detail.Should().Be(creator.Unauthorized().Detail);
        problem
            .Extensions["error"]
            .Should()
            .BeEquivalentTo(
                new ProblemDetailsError { Code = CommonErrorCodes.Unauthenticated, Message = problem.Detail! }
            );
    }

    [Fact]
    public void should_compute_headers_for_rate_limited_and_unavailable_errors()
    {
        // given
        var creator = _CreateCreator(localizer: null);
        var rateLimit = new RateLimitedError(
            TimeSpan.FromMilliseconds(1500),
            new ErrorDescriptor("app:otp_limit", "Wait before requesting another code."),
            limit: 5,
            windowSeconds: 60
        );
        var unavailableWithoutRetry = UnavailableError.Instance;
        var unavailableWithRetry = new UnavailableError(
            new ErrorDescriptor("app:cache_down", "Cache is down."),
            TimeSpan.FromMilliseconds(2100)
        );

        // when
        var rateProblem = ErrorProblemDetails.Create(
            rateLimit,
            creator,
            mappings: null,
            out var rateRetryAfter,
            out var rateNoStore
        );
        var unavailableProblemA = ErrorProblemDetails.Create(
            unavailableWithoutRetry,
            creator,
            mappings: null,
            out var unavailableRetryA,
            out var unavailableNoStoreA
        );
        var unavailableProblemB = ErrorProblemDetails.Create(
            unavailableWithRetry,
            creator,
            mappings: null,
            out var unavailableRetryB,
            out var unavailableNoStoreB
        );

        // then
        rateProblem.Status.Should().Be(StatusCodes.Status429TooManyRequests);
        rateProblem.Detail.Should().Be("Wait before requesting another code.");
        rateProblem.Extensions["retryAfter"].Should().Be(2);
        rateProblem.Extensions["limit"].Should().Be(5);
        rateProblem.Extensions["windowSeconds"].Should().Be(60);
        rateRetryAfter.Should().Be(2);
        rateNoStore.Should().BeFalse();

        unavailableProblemA.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        unavailableProblemA.Extensions.Should().NotContainKey("retryAfter");
        unavailableRetryA.Should().BeNull();
        unavailableNoStoreA.Should().BeTrue();

        unavailableProblemB.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        unavailableProblemB.Detail.Should().Be("Cache is down.");
        unavailableProblemB.Extensions["retryAfter"].Should().Be(3);
        unavailableRetryB.Should().Be(3);
        unavailableNoStoreB.Should().BeTrue();
    }

    private static IProblemDetailsCreator _CreateCreator(IErrorDescriptionLocalizer? localizer)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        services.AddHttpContextAccessor();

        if (localizer is not null)
        {
            services.AddSingleton(localizer);
        }

        services.AddHeadlessProblemDetails();

        return services.BuildServiceProvider().GetRequiredService<IProblemDetailsCreator>();
    }

    private sealed record BranchClosedError : CustomError
    {
        public override string Code => "app:branch_closed";

        public override string Message => "The branch is closed.";
    }

    private sealed class NoAccessLocalizer : IErrorDescriptionLocalizer
    {
        public string? Localize(ErrorDescriptor error) =>
            string.Equals(error.Code, "app:no_access", StringComparison.Ordinal) ? "المالك فقط يمكنه الأرشفة" : null;
    }
}
