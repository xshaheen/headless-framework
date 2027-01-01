// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class HeadlessProblemDetailsOptionsTests : TestBase
{
    [Fact]
    public void should_refuse_to_map_an_exception_the_framework_already_maps()
    {
        // given
        var options = new HeadlessProblemDetailsOptions();

        // when
        var mapConflict = () => options.MapException<ConflictException>(StatusCodes.Status400BadRequest);
        var mapVersionMismatch = () => options.MapException<VersionMismatchException>(StatusCodes.Status400BadRequest);
        var mapDerivedTimeout = () =>
            options.MapException<SlowDependencyException>(StatusCodes.Status503ServiceUnavailable);
        var mapDbUpdate = () =>
            options.MapException<Microsoft.EntityFrameworkCore.DbUpdateException>(StatusCodes.Status409Conflict);

        // then - a derived type is refused too: the handler's own case would catch it first
        mapConflict.Should().Throw<InvalidOperationException>().WithMessage("*ConflictException*");
        mapVersionMismatch.Should().Throw<InvalidOperationException>().WithMessage("*VersionMismatchException*");
        mapDerivedTimeout.Should().Throw<InvalidOperationException>().WithMessage("*SlowDependencyException*");
        mapDbUpdate.Should().Throw<InvalidOperationException>().WithMessage("*DbUpdateException*");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(399)]
    [InlineData(600)]
    public void should_refuse_a_status_that_is_not_an_error(int statusCode)
    {
        // given
        var options = new HeadlessProblemDetailsOptions();

        // when
        var mapException = () => options.MapException<QuotaException>(statusCode);
        var mapError = () => options.MapError<QuotaError>(statusCode);

        // then
        mapException.Should().Throw<ArgumentOutOfRangeException>();
        mapError.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_refuse_to_map_a_kind_of_the_framework()
    {
        // given
        var options = new HeadlessProblemDetailsOptions();

        // when
        var mapKind = () => options.MapError<ConflictError>(StatusCodes.Status402PaymentRequired);
        var mapEveryError = () => options.MapError<Error>(StatusCodes.Status402PaymentRequired);

        // then
        mapKind.Should().Throw<InvalidOperationException>().WithMessage("*ConflictError*");
        mapEveryError.Should().Throw<InvalidOperationException>();
        options.MappedStatusCodes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(true, StatusCodes.Status502BadGateway)]
    public void should_answer_an_application_error_as_its_kind_and_let_a_mapping_change_only_the_status(
        bool mapped,
        int expectedStatus
    )
    {
        // given
        var options = new HeadlessProblemDetailsOptions();
        if (mapped)
        {
            options.MapError<CarrierFailedError>(StatusCodes.Status502BadGateway);
        }

        var error = new CarrierFailedError { RetryAfter = TimeSpan.FromSeconds(7) };

        // when
        var problem = ErrorProblemDetails.Create(
            error,
            _CreateCreator(),
            options,
            out var retryAfterSeconds,
            out var noStore
        );

        // then
        problem.Status.Should().Be(expectedStatus);
        problem.Detail.Should().Be("The carrier did not answer.");
        retryAfterSeconds.Should().Be(7);
        noStore.Should().BeTrue();
    }

    [Fact]
    public void should_use_the_most_derived_mapping_and_let_a_later_registration_replace_an_earlier_one()
    {
        // given
        var options = new HeadlessProblemDetailsOptions()
            .MapError<QuotaError>(StatusCodes.Status409Conflict)
            .MapError<QuotaError>(StatusCodes.Status429TooManyRequests)
            .MapError<DailyQuotaError>(StatusCodes.Status403Forbidden);

        // when
        options.TryGetStatusCode(new QuotaError(), out var quotaStatus).Should().BeTrue();
        options.TryGetStatusCode(new DailyQuotaError(), out var dailyStatus).Should().BeTrue();

        // then
        quotaStatus.Should().Be(StatusCodes.Status429TooManyRequests);
        dailyStatus.Should().Be(StatusCodes.Status403Forbidden);
        options
            .MappedStatusCodes.Should()
            .BeEquivalentTo([StatusCodes.Status429TooManyRequests, StatusCodes.Status403Forbidden]);
    }

    [Fact]
    public void should_add_up_the_mappings_of_every_registration_call()
    {
        // given - AddHeadless() registers the problem-details services without mappings; the application adds its own
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        services.AddHttpContextAccessor();
        services.AddHeadlessProblemDetails();
        services.AddHeadlessProblemDetails(problems =>
            problems.MapError<QuotaError>(StatusCodes.Status429TooManyRequests)
        );
        services.AddHeadlessProblemDetails(problems =>
            problems.MapException<QuotaException>(StatusCodes.Status402PaymentRequired)
        );

        // when
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HeadlessProblemDetailsOptions>>().Value;

        // then
        options
            .MappedStatusCodes.Should()
            .BeEquivalentTo([StatusCodes.Status429TooManyRequests, StatusCodes.Status402PaymentRequired]);
    }

    [Fact]
    public void should_build_a_mapped_error_with_its_status_and_descriptor()
    {
        // given
        var creator = _CreateCreator();
        var options = new HeadlessProblemDetailsOptions().MapError<QuotaError>(StatusCodes.Status429TooManyRequests);
        var error = new QuotaError();

        // when
        var problem = ErrorProblemDetails.Create(error, creator, options);

        // then
        problem.Status.Should().Be(StatusCodes.Status429TooManyRequests);
        problem.Detail.Should().Be("The quota is used up.");
        problem.Extensions["error"].Should().BeOfType<ProblemDetailsError>().Which.Code.Should().Be("app:quota");
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, HeadlessProblemDetailsConstants.Titles.BadRequest)]
    [InlineData(StatusCodes.Status401Unauthorized, HeadlessProblemDetailsConstants.Titles.Unauthorized)]
    [InlineData(StatusCodes.Status403Forbidden, HeadlessProblemDetailsConstants.Titles.Forbidden)]
    [InlineData(StatusCodes.Status404NotFound, HeadlessProblemDetailsConstants.Titles.EntityNotFound)]
    [InlineData(StatusCodes.Status408RequestTimeout, HeadlessProblemDetailsConstants.Titles.RequestTimeout)]
    [InlineData(StatusCodes.Status409Conflict, HeadlessProblemDetailsConstants.Titles.Conflict)]
    [InlineData(StatusCodes.Status412PreconditionFailed, HeadlessProblemDetailsConstants.Titles.PreconditionFailed)]
    [InlineData(StatusCodes.Status413PayloadTooLarge, HeadlessProblemDetailsConstants.Titles.PayloadTooLarge)]
    [InlineData(StatusCodes.Status422UnprocessableEntity, HeadlessProblemDetailsConstants.Titles.UnprocessableEntity)]
    [InlineData(StatusCodes.Status428PreconditionRequired, HeadlessProblemDetailsConstants.Titles.PreconditionRequired)]
    [InlineData(StatusCodes.Status429TooManyRequests, HeadlessProblemDetailsConstants.Titles.TooManyRequests)]
    [InlineData(StatusCodes.Status500InternalServerError, HeadlessProblemDetailsConstants.Titles.InternalError)]
    [InlineData(StatusCodes.Status501NotImplemented, HeadlessProblemDetailsConstants.Titles.NotImplemented)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, HeadlessProblemDetailsConstants.Titles.ServiceUnavailable)]
    // The framework has no title for these, so they keep ASP.NET Core's.
    [InlineData(StatusCodes.Status402PaymentRequired, "Payment Required")]
    [InlineData(StatusCodes.Status502BadGateway, "Bad Gateway")]
    public void should_title_a_mapped_error_as_the_framework_titles_its_status(int statusCode, string title)
    {
        // given
        var options = new HeadlessProblemDetailsOptions().MapError<QuotaError>(statusCode);

        // when
        var problem = ErrorProblemDetails.Create(new QuotaError(), _CreateCreator(), options);

        // then
        problem.Status.Should().Be(statusCode);
        problem.Title.Should().Be(title);
    }

    [Fact]
    public void should_report_no_status_for_an_error_the_application_may_map()
    {
        // given
        var error = new QuotaError();

        // when
        var status = ErrorProblemDetails.GetStatusCode(error);
        var unmapped = ErrorProblemDetails.Create(error, _CreateCreator(), new HeadlessProblemDetailsOptions());

        // then
        status.Should().BeNull();
        unmapped.Status.Should().Be(StatusCodes.Status409Conflict);
    }

    private static IProblemDetailsCreator _CreateCreator()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        services.AddHttpContextAccessor();
        services.AddHeadlessProblemDetails();

        return services.BuildServiceProvider().GetRequiredService<IProblemDetailsCreator>();
    }

    private sealed class SlowDependencyException : TimeoutException;

    private sealed class QuotaException : Exception;

    private record QuotaError() : ConflictError("app:quota", "The quota is used up.");

    private sealed record DailyQuotaError : QuotaError;

    private sealed record CarrierFailedError()
        : UnavailableError("shipping:carrier_failed", "The carrier did not answer.");
}
