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
            new NotFoundError("order:not_found", "The order does not exist."),
            ValidationError.FromFields(("name", "Name is required")),
            new ForbiddenError("app:no_access", "No access."),
            Error.Unauthenticated(),
            Error.PreconditionFailed(),
            Error.RateLimited(TimeSpan.FromSeconds(10)),
            Error.Unavailable(),
            Error.InvalidRequest(),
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
    public void should_give_a_catalog_kind_the_status_of_an_error_of_that_kind()
    {
        // given
        var errors = new Dictionary<ResourceCatalogErrorKind, Error>
        {
            [ResourceCatalogErrorKind.InvalidRequest] = Error.InvalidRequest(),
            [ResourceCatalogErrorKind.Validation] = ValidationError.FromFields(("name", "Name is required")),
            [ResourceCatalogErrorKind.Unauthenticated] = Error.Unauthenticated(),
            [ResourceCatalogErrorKind.Forbidden] = new ForbiddenError("app:no_access", "No access."),
            [ResourceCatalogErrorKind.NotFound] = new NotFoundError("order:not_found", "The order does not exist."),
            [ResourceCatalogErrorKind.Conflict] = new ConflictError("app:taken", "Taken."),
            [ResourceCatalogErrorKind.PreconditionFailed] = Error.PreconditionFailed(),
            [ResourceCatalogErrorKind.RateLimited] = Error.RateLimited(TimeSpan.FromSeconds(10)),
            [ResourceCatalogErrorKind.Unavailable] = Error.Unavailable(),
        };

        // when
        var statuses = Enum.GetValues<ResourceCatalogErrorKind>()
            .ToDictionary(kind => kind, ErrorProblemDetails.GetStatusCode);

        // then
        statuses
            .Should()
            .Equal(errors.ToDictionary(pair => pair.Key, pair => (int?)ErrorProblemDetails.GetStatusCode(pair.Value)));
        ErrorProblemDetails.GetStatusCode((ResourceCatalogErrorKind)99).Should().BeNull();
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
        var error = new ForbiddenError("app:no_access", "Only owners can archive.");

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
        var error = new ForbiddenError("app:no_access", "Only owners can archive.");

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
        var error = new UnauthenticatedError("auth:expired", "Session expired.");

        // when
        var problem = ErrorProblemDetails.Create(error, creator, mappings: null);

        // then
        problem.Status.Should().Be(StatusCodes.Status401Unauthorized);
        problem.Detail.Should().Be("Session expired.");
    }

    [Fact]
    public void should_keep_the_default_detail_for_the_standard_unauthenticated_error()
    {
        // given
        var creator = _CreateCreator(localizer: null);

        // when
        var problem = ErrorProblemDetails.Create(Error.Unauthenticated(), creator, mappings: null);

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
            "app:otp_limit",
            "Wait before requesting another code.",
            TimeSpan.FromMilliseconds(1500)
        )
        {
            Limit = 5,
            WindowSeconds = 60,
        };
        var unavailableWithoutRetry = Error.Unavailable();
        var unavailableWithRetry = new UnavailableError("app:cache_down", "Cache is down.")
        {
            RetryAfter = TimeSpan.FromMilliseconds(2100),
        };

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

    private sealed record BranchClosedError() : ConflictError("app:branch_closed", "The branch is closed.");

    private sealed class NoAccessLocalizer : IErrorDescriptionLocalizer
    {
        public string? Localize(Error error) =>
            string.Equals(error.Code, "app:no_access", StringComparison.Ordinal) ? "المالك فقط يمكنه الأرشفة" : null;
    }
}
