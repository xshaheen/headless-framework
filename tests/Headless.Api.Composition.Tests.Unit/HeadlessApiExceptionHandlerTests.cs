// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using FluentValidation.Results;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Logging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using HeadlessApiExceptionHandler = Headless.Api.HeadlessApiExceptionHandler;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Tests;

public sealed class HeadlessApiExceptionHandlerTests : TestBase
{
    [Fact]
    public async Task should_return_false_for_unknown_exception()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var creator = Substitute.For<IProblemDetailsCreator>();
        var handler = _CreateHandler(problemDetailsService, creator);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new InvalidOperationException("not framework-known"),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_map_missing_tenant_context_exception_to_403()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 403
                    && c.ProblemDetails.Title == HeadlessProblemDetailsConstants.Titles.Forbidden
                    && ((ErrorDescriptor)c.ProblemDetails.Extensions["error"]!).Code == GeneralErrorCodes.TenantRequired
                )
            );
    }

    [Fact]
    public async Task should_describe_missing_tenant_context_in_the_culture_of_each_request()
    {
        // given
        var written = new List<ProblemDetails>();
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written.Add(c.ProblemDetails)))
            .Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var originalUiCulture = CultureInfo.CurrentUICulture;

        // when: the first request runs under English, the next under Arabic
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            await handler.TryHandleAsync(new DefaultHttpContext(), new MissingTenantContextException(), AbortToken);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            await handler.TryHandleAsync(new DefaultHttpContext(), new MissingTenantContextException(), AbortToken);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }

        // then
        written.Should().HaveCount(2);
        var arabicDescription = Messages.ResourceManager.GetString(
            GeneralErrorCodes.TenantRequired,
            CultureInfo.GetCultureInfo("ar")
        );
        written[1].Detail.Should().Be(arabicDescription);
        written[1]
            .Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Description.Should()
            .Be(arabicDescription);
        written[1].Detail.Should().NotBe(written[0].Detail);
    }

    [Fact]
    public async Task should_describe_exception_in_request_culture_after_localization_has_unwound()
    {
        // given - request localization chose Arabic, but the exception has unwound past it, so the flow is
        // back on the server's English culture when the handler runs
        var written = new List<ProblemDetails>();
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written.Add(c.ProblemDetails)))
            .Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var arabic = CultureInfo.GetCultureInfo("ar");
        var english = CultureInfo.GetCultureInfo("en");
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(arabic), provider: null)
        );
        using var serverCulture = CultureHelper.Use(english);

        // when
        await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        var arabicDescription = Messages.ResourceManager.GetString(GeneralErrorCodes.TenantRequired, arabic);
        written.Should().ContainSingle().Which.Detail.Should().Be(arabicDescription);
        written[0]
            .Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Description.Should()
            .Be(arabicDescription);
        CultureInfo.CurrentUICulture.Should().Be(english, "the request culture applies only while the handler runs");
    }

    [Fact]
    public async Task should_map_conflict_exception_to_409_with_errors_extension()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        var errors = new[] { new ErrorDescriptor("conflict_code", "conflict description") };

        // when
        var result = await handler.TryHandleAsync(httpContext, new ConflictException(errors), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 409 && c.ProblemDetails.Extensions.ContainsKey("errors")
                )
            );
    }

    [Theory]
    [InlineData(1500, 2)]
    [InlineData(0, 1)]
    public async Task should_map_too_many_requests_exception_to_429_with_retry_after_header(
        int retryAfterMilliseconds,
        int expectedSeconds
    )
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        var error = new ErrorDescriptor("otp_attempts_exceeded", "Too many codes.");
        var exception = new TooManyRequestsException(TimeSpan.FromMilliseconds(retryAfterMilliseconds), error);

        // when
        var result = await handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        httpContext
            .Response.Headers.RetryAfter.ToString()
            .Should()
            .Be(expectedSeconds.ToString(CultureInfo.InvariantCulture));
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 429
                    && Equals(c.ProblemDetails.Extensions["retryAfter"], expectedSeconds)
                    && Equals(c.ProblemDetails.Extensions["error"], error)
                )
            );
    }

    [Fact]
    public async Task should_map_validation_exception_to_422_with_field_errors_extension()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        var failures = new[] { new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" } };

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new FluentValidation.ValidationException(failures),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 422 && c.ProblemDetails.Extensions.ContainsKey("errors")
                )
            );
    }

    [Fact]
    public async Task should_map_if_match_required_exception_to_428_if_match_required()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new IfMatchRequiredException(), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 428
                    && ((ErrorDescriptor)c.ProblemDetails.Extensions["error"]!).Code
                        == GeneralErrorCodes.IfMatchRequired
                )
            );
    }

    [Fact]
    public async Task should_map_entity_not_found_exception_to_404()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new EntityNotFoundException("User", "123"), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task should_write_the_same_problem_for_a_thrown_failure_as_for_the_returned_error_of_its_kind()
    {
        // given - one creator for both paths, so its frozen clock and build info cannot differ between them
        var creator = _CreateRealCreator();
        var reason = new ErrorDescriptor("app:session_expired", "Your session expired.");
        var conflicts = new[] { new ErrorDescriptor("app:taken", "The name is taken.") };
        var failures = new[] { new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" } };
        (Exception Thrown, ApiResultError Returned)[] pairs =
        [
            (new UnauthorizedException(reason), new UnauthorizedError(reason)),
            (new ForbiddenException(reason), new ForbiddenError(reason)),
            (new ConflictException(conflicts), new ConflictError(conflicts)),
            (
                new FluentValidation.ValidationException(failures),
                new ValidationError
                {
                    Errors = FluentValidation.HeadlessFluentValidationExtensions.ToErrorDescriptors(failures),
                }
            ),
            (new EntityNotFoundException("Order", "1"), new NotFoundError { Entity = "Order", Key = "1" }),
        ];

        foreach (var (thrown, returned) in pairs)
        {
            ProblemDetails? written = null;
            var problemDetailsService = Substitute.For<IProblemDetailsService>();
            problemDetailsService
                .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
                .Returns(true);
            var handler = _CreateHandler(problemDetailsService, creator);
            var httpContext = new DefaultHttpContext();

            // when
            await handler.TryHandleAsync(httpContext, thrown, AbortToken);

            // then
            var expected = ApiResultErrorProblemDetails.Create(returned, creator, mappings: null);
            httpContext.Response.StatusCode.Should().Be(expected.Status, thrown.GetType().Name);
            written.Should().BeEquivalentTo(expected, thrown.GetType().Name);
        }
    }

    [Fact]
    public async Task should_answer_an_exception_the_application_mapped_with_its_status_and_description()
    {
        // given - the base type is mapped, so the derived exception the service throws takes the mapping
        ProblemDetails? written = null;
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
            .Returns(true);
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired,
            e => new ErrorDescriptor("billing:declined", e.Reason)
        );
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), mappings: mappings);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new CardDeclinedException("The card was declined."),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status402PaymentRequired);
        written!.Status.Should().Be(StatusCodes.Status402PaymentRequired);
        written.Detail.Should().Be("The card was declined.");
        written.Extensions["error"].Should().BeOfType<ErrorDescriptor>().Which.Code.Should().Be("billing:declined");
    }

    [Fact]
    public async Task should_write_only_the_standard_fields_for_a_mapped_exception_without_a_description()
    {
        // given
        ProblemDetails? written = null;
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
            .Returns(true);
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired
        );
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), mappings: mappings);

        // when
        await handler.TryHandleAsync(new DefaultHttpContext(), new CardDeclinedException("secret detail"), AbortToken);

        // then - the exception's own message stays in the logs
        written!.Status.Should().Be(StatusCodes.Status402PaymentRequired);
        written.Extensions.Should().NotContainKey("error");
        written.Detail.Should().NotBe("secret detail");
    }

    [Fact]
    public async Task should_leave_an_exception_no_mapping_covers_to_the_next_handler()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired
        );
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), mappings: mappings);

        // when
        var result = await handler.TryHandleAsync(
            new DefaultHttpContext(),
            new InvalidOperationException("not mapped"),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    private class PaymentException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    private sealed class CardDeclinedException(string reason) : PaymentException(reason);

    [Fact]
    public async Task should_map_db_update_concurrency_exception_to_409_via_type_name_match()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new DbUpdateConcurrencyException("Concurrency conflict"),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    public static TheoryData<string, string> UniqueViolations =>
        new()
        {
            { "postgresql", "23505" },
            { "sqlserver", "2627" },
            { "sqlserver", "2601" },
            // SqlClient's Number is the first error; a duplicate key reported behind another error still counts.
            { "sqlserver-not-first", "2627" },
            { "sqlite", "2067" },
            { "sqlite", "1555" },
        };

    private static Exception _CreateProviderException(string provider, string code)
    {
        return provider switch
        {
            "postgresql" => new Tests.Fakes.SqlStateDbException(code),
            "sqlserver" => new Microsoft.Data.SqlClient.SqlException(int.Parse(code, CultureInfo.InvariantCulture)),
            "sqlserver-not-first" => new Microsoft.Data.SqlClient.SqlException(
                8152,
                int.Parse(code, CultureInfo.InvariantCulture)
            ),
            "sqlite" => new Microsoft.Data.Sqlite.SqliteException(int.Parse(code, CultureInfo.InvariantCulture)),
            _ => new InvalidOperationException(code),
        };
    }

    [Theory]
    [MemberData(nameof(UniqueViolations))]
    public async Task should_map_db_update_exception_to_409_unique_violation_when_provider_reports_unique_violation(
        string provider,
        string code
    )
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new DbUpdateException("save failed", _CreateProviderException(provider, code)),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        // the provider message can carry the duplicate value, so neither the exception nor its text is logged
        logger
            .Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5013 && e.Level == LogLevel.Warning)
            .Which.Exception.Should()
            .BeNull();
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 409
                    && ((IEnumerable<ErrorDescriptor>)c.ProblemDetails.Extensions["errors"]!).Single().Code
                        == "g:unique_violation"
                )
            );
    }

    public static TheoryData<string, string> OtherDatabaseFailures =>
        new()
        {
            { "postgresql", "23503" },
            { "sqlserver", "547" },
            { "sqlite", "787" },
            { "none", "not a provider error" },
        };

    [Theory]
    [MemberData(nameof(OtherDatabaseFailures))]
    public async Task should_not_handle_db_update_exception_when_cause_is_not_a_unique_violation(
        string provider,
        string code
    )
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new DbUpdateException("save failed", _CreateProviderException(provider, code)),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_not_handle_provider_unique_violation_when_not_wrapped_by_ef()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new Tests.Fakes.SqlStateDbException("23505"),
            AbortToken
        );

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_map_lock_acquisition_timeout_to_503_resource_busy_without_retry_after()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new LockAcquisitionTimeoutException("Wallet:42"),
            AbortToken
        );

        // then — contention on the server, not a slow client, and no invented Retry-After
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 503
                    && !c.ProblemDetails.Extensions.ContainsKey("retryAfter")
                    && c.ProblemDetails.Extensions["error"] is ErrorDescriptor
                    && ((ErrorDescriptor)c.ProblemDetails.Extensions["error"]!).Code == GeneralErrorCodes.ResourceBusy
                )
            );
        logger.Entries.Should().Contain(e => e.EventId.Id == 5014 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_map_service_unavailable_to_503_with_no_store_and_without_retry_after()
    {
        // given
        ProblemDetails? written = null;
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
            .Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();
        var error = new ErrorDescriptor("otp_unavailable", "Codes cannot be sent right now.");
        var exception = new ServiceUnavailableException(
            "The OTP store is unavailable.",
            error,
            new InvalidOperationException("redis-prod-01:6379 refused the connection")
        );

        // when
        var result = await handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        written!.Extensions["error"].Should().BeSameAs(error);
        written.Detail.Should().NotContain("redis-prod-01");
        logger.Entries.Should().Contain(e => e.EventId.Id == 5016 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_map_tenant_mismatch_to_403_without_either_tenant_id()
    {
        // given
        ProblemDetails? written = null;
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
            .Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new TenantMismatchException("charity-b", "charity-a"),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        ((ErrorDescriptor)written!.Extensions["error"]!).Code.Should().Be(GeneralErrorCodes.TenantMismatch);
        written.Detail.Should().NotContain("charity-a").And.NotContain("charity-b");
    }

    [Fact]
    public async Task should_not_leak_the_locked_resource_name_into_the_response()
    {
        // given
        ProblemDetails? written = null;
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written = c.ProblemDetails))
            .Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());

        // when
        await handler.TryHandleAsync(
            new DefaultHttpContext(),
            new LockAcquisitionTimeoutException("Wallet:secret-42"),
            AbortToken
        );

        // then — the resource name describes server internals, so it stays in the logs
        written.Should().NotBeNull();
        written!.Detail.Should().NotContain("secret-42");
        written
            .Extensions.Values.OfType<ErrorDescriptor>()
            .Should()
            .AllSatisfy(e => e.Description.Should().NotContain("secret-42"));
    }

    [Fact]
    public async Task should_map_timeout_exception_to_503_without_retry_after()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new TimeoutException("timed out"), AbortToken);

        // then - a dependency that timed out on the server, not a client that was slow to send (408)
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == 503 && !c.ProblemDetails.Extensions.ContainsKey("retryAfter")
                )
            );
    }

    [Fact]
    public async Task should_map_not_implemented_exception_to_501()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new NotImplementedException(), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status501NotImplemented);
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest, HeadlessProblemDetailsConstants.Titles.BadRequest)]
    [InlineData(StatusCodes.Status413PayloadTooLarge, HeadlessProblemDetailsConstants.Titles.PayloadTooLarge)]
    public async Task should_map_bad_http_request_exception_to_its_status_without_the_exception_message(
        int statusCode,
        string expectedTitle
    )
    {
        // given
        const string sentinel = "LEAKED-BINDING-DETAIL";
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(
            httpContext,
            new BadHttpRequestException(sentinel, statusCode),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(statusCode);
        await problemDetailsService
            .Received(1)
            .TryWriteAsync(
                Arg.Is<ProblemDetailsContext>(c =>
                    c.ProblemDetails.Status == statusCode
                    && c.ProblemDetails.Title == expectedTitle
                    && c.ProblemDetails.Detail != null
                    && !c.ProblemDetails.Detail.Contains(sentinel, StringComparison.Ordinal)
                )
            );

        // the reason the body leaves out reaches the log instead
        logger
            .Entries.Should()
            .Contain(e =>
                e.EventId.Id == 5015
                && e.Level == LogLevel.Information
                && e.Exception is BadHttpRequestException
                && e.Exception.Message == sentinel
            );
    }

    [Fact]
    public async Task should_map_operation_canceled_exception_to_499_with_no_body_when_request_aborted()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        // when
        var result = await handler.TryHandleAsync(httpContext, new OperationCanceledException(), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        responseBody.Length.Should().Be(0); // No body for cancellation
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_return_false_for_canceled_when_request_was_not_aborted()
    {
        // given - OCE thrown but RequestAborted not signaled (server-side cancellation, e.g.
        // RequestTimeouts middleware fired its own token, or a library threw OCE for a non-abort
        // reason). 499 ("Client Closed Request") would be misleading; let the default handler render.
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new OperationCanceledException(), AbortToken);

        // then
        result.Should().BeFalse();
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_map_inner_operation_canceled_to_499_with_no_body()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        var inner = new OperationCanceledException("inner");
        var outer = new InvalidOperationException("outer", inner);

        // when
        var result = await handler.TryHandleAsync(httpContext, outer, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_map_aggregate_with_non_first_canceled_to_499()
    {
        // given - AggregateException whose first inner is NOT OCE; OCE is the second inner.
        // Reproduces a Task.WhenAll(taskA, taskB) where taskA failed and taskB cancelled.
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        var aggregate = new AggregateException(
            new InvalidOperationException("first inner is not cancellation"),
            new OperationCanceledException("second inner is cancellation")
        );

        // when
        var result = await handler.TryHandleAsync(httpContext, aggregate, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_map_aggregate_with_canceled_nested_in_non_first_child_to_499()
    {
        // given - AggregateException whose second inner is a non-AggregateException wrapping OCE.
        // Flatten() alone would not unwrap a regular Exception's InnerException, so this asserts
        // the recursive helper looks inside non-aggregate inners too.
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        var aggregate = new AggregateException(
            new InvalidOperationException("first"),
            new InvalidOperationException("second wraps cancellation", new OperationCanceledException())
        );

        // when
        var result = await handler.TryHandleAsync(httpContext, aggregate, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_event_id_5002_and_add_activity_event_when_request_aborted()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        using var activity = new Activity("TestActivity");
        activity.Start();
        var activityFeature = Substitute.For<IHttpActivityFeature>();
        activityFeature.Activity.Returns(activity);
        httpContext.Features.Set(activityFeature);

        // when
        var result = await handler.TryHandleAsync(httpContext, new OperationCanceledException(), AbortToken);

        // then
        result.Should().BeTrue();
        logger.Entries.Should().Contain(e => e.EventId.Id == 5002);
        activity.Events.Should().ContainSingle(e => e.Name == "Client cancelled the request");
        activity.Stop();
    }

    [Fact]
    public async Task should_return_false_when_canceled_after_response_started()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        httpContext.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        // when
        var result = await handler.TryHandleAsync(httpContext, new OperationCanceledException(), AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_fall_back_to_write_as_json_when_problem_details_service_returns_false()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(false);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.ContentType.Should().Be("application/problem+json");

        responseBody.Position = 0;
        using var doc = await JsonDocument.ParseAsync(responseBody, cancellationToken: AbortToken);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(403);
        doc.RootElement.GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(GeneralErrorCodes.TenantRequired);
    }

    [Fact]
    public async Task should_return_false_when_problem_details_service_fails_after_response_started()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(false);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_leak_inner_exception_or_message_in_fallback_response()
    {
        // given - exception with sensitive inner exception and custom message
        var sensitiveInner = new InvalidOperationException("INNER_SECRET_DETAIL");
        var exception = new MissingTenantContextException("CUSTOM_OUTER_MESSAGE", sensitiveInner)
        {
            Data = { ["Sensitive.Layer.Tag"] = "SENSITIVE_LAYER_TAG" },
        };

        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(false);
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        // when
        await handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then - response body must not contain any exception-internal content
        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody);
        var body = await reader.ReadToEndAsync(AbortToken);

        body.Should().NotContain("INNER_SECRET_DETAIL");
        body.Should().NotContain("CUSTOM_OUTER_MESSAGE");
        body.Should().NotContain("SENSITIVE_LAYER_TAG");
        body.Should().NotContain("Sensitive.Layer.Tag");
        body.Should().Contain(GeneralErrorCodes.TenantRequired);
    }

    [Fact]
    public async Task should_return_false_when_accept_header_is_html_only()
    {
        // given - Accept-header gate must run BEFORE TryWriteAsync. Browser-style requests that
        // only accept HTML must yield false so the platform's default page renders.
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = "text/html"; // Explicit non-JSON accept

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        // Body never written; status not mutated; primary writer not invoked.
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Theory]
    [InlineData("application/json;q=0")]
    [InlineData("application/problem+json;q=0")]
    [InlineData("application/problem+json;q=0, */*;q=1")]
    [InlineData("application/json;q=1, application/problem+json;q=0")]
    [InlineData("application/json;q=0, application/problem+json;q=0, */*;q=1")]
    [InlineData("*/*;q=0")]
    public async Task should_return_false_when_accept_header_rejects_json_with_zero_quality(string acceptHeader)
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = acceptHeader;

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_5007_when_fallback_write_fails()
    {
        // given - TryWriteAsync fails, but WriteAsJsonAsync (the manual fallback) throws
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(false);

        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);

        var httpContext = new DefaultHttpContext();
        // Force WriteAsJsonAsync to fail by providing a body that throws on write
        var failingStream = Substitute.For<Stream>();
        failingStream.CanWrite.Returns(true);
        failingStream
            .WriteAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new IOException("disk full")));
        httpContext.Response.Body = failingStream;

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.EventId.Id == 5007 && e.Level == LogLevel.Error);
        logger.Entries.Should().Contain(e => e.Message.Contains("IOException"));
    }

    [Fact]
    public async Task should_return_false_when_fallback_write_is_canceled()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(false);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        var failingStream = Substitute.For<Stream>();
        failingStream.CanWrite.Returns(true);
        failingStream
            .WriteAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new OperationCanceledException()));
        httpContext.Response.Body = failingStream;

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        // Should not log 5007 for cancellation (it has its own catch block)
        logger.Entries.Should().NotContain(e => e.EventId.Id == 5007);
    }

    [Fact]
    public async Task should_return_false_and_log_event_id_5008_when_primary_writer_throws()
    {
        // given - IProblemDetailsService.TryWriteAsync throws a non-OCE exception
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Any<ProblemDetailsContext>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("primary write failure"));
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.EventId.Id == 5008 && e.Level == LogLevel.Warning);
        // The Exception parameter is passed to the logger so the stack trace is captured.
        logger.Entries.Single(e => e.EventId.Id == 5008).Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_false_and_log_event_id_5009_when_creator_throws()
    {
        // given - IProblemDetailsCreator factory throws while building the ProblemDetails
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .Forbidden(
                detail: Arg.Any<string?>(),
                error: Arg.Is<ErrorDescriptor?>(e => e != null && e.Code == GeneralErrorCodes.TenantRequired)
            )
            .Returns(_ => throw new InvalidOperationException("creator failure"));
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, creator, logger);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.EventId.Id == 5009 && e.Level == LogLevel.Warning);
        logger.Entries.Single(e => e.EventId.Id == 5009).Exception.Should().BeOfType<InvalidOperationException>();
        // Primary writer never invoked because the creator failed before it.
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_db_concurrency_exception_with_event_id_5003()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        await handler.TryHandleAsync(httpContext, new DbUpdateConcurrencyException("conflict"), AbortToken);

        // then
        logger.Entries.Should().Contain(e => e.EventId.Id == 5003 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_log_timeout_exception_with_event_id_5004()
    {
        // given
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();

        // when
        await handler.TryHandleAsync(httpContext, new TimeoutException("timed out"), AbortToken);

        // then - Fix 11 raised the level from Debug to Warning so timeouts appear in default sinks.
        logger.Entries.Should().Contain(e => e.EventId.Id == 5004 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_log_5006_via_early_guard_and_skip_try_write_async_when_response_has_started_at_entry()
    {
        // given - response has already started before the handler runs; the early guard must
        // short-circuit before attempting to mutate StatusCode or call TryWriteAsync.
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        logger
            .Entries.Should()
            .Contain(e =>
                e.EventId.Id == 5006
                && e.Level == LogLevel.Error
                && e.Message.Contains(nameof(MissingTenantContextException))
            );
        await problemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_5006_via_fallback_guard_when_try_write_async_starts_response_then_fails()
    {
        // given - HasStarted is false at entry (early guard passes), but TryWriteAsync flips it to
        // true mid-write and then returns false. The fallback guard must catch this and log 5006.
        var responseFeature = new MutableResponseFeature();
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Any<ProblemDetailsContext>())
            .Returns(_ =>
            {
                responseFeature.HasStarted = true;
                return ValueTask.FromResult(false);
            });
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(problemDetailsService, _CreateRealCreator(), logger);
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(responseFeature);

        // when
        var result = await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        logger.Entries.Should().Contain(e => e.EventId.Id == 5006 && e.Level == LogLevel.Error);
        await problemDetailsService.Received(1).TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_the_request_path_with_a_declared_credential_replaced()
    {
        // given: a signed-URL style path whose last segment is a credential
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService.TryWriteAsync(Arg.Any<ProblemDetailsContext>()).Returns(true);
        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = _CreateHandler(
            problemDetailsService,
            _CreateRealCreator(),
            logger,
            pathRedactors: [new BlobsPathRedactor()]
        );
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/blobs/live-token";

        // when
        await handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        logger.Entries.Should().NotBeEmpty();
        logger.Entries.Should().OnlyContain(e => !e.Message.Contains("live-token", StringComparison.Ordinal));
        logger.Entries.Should().Contain(e => e.Message.Contains("/blobs/***", StringComparison.Ordinal));
    }

    private sealed class BlobsPathRedactor : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = path.StartsWith("/blobs/", StringComparison.Ordinal) ? "/blobs/***" : null;

            return redacted is not null;
        }
    }

    private static HeadlessApiExceptionHandler _CreateHandler(
        IProblemDetailsService problemDetailsService,
        IProblemDetailsCreator creator,
        ILogger<HeadlessApiExceptionHandler>? logger = null,
        HeadlessProblemDetailsOptions? mappings = null,
        ILogPathRedactor[]? pathRedactors = null
    )
    {
        var jsonOptions = Options.Create(new JsonOptions());
        return new HeadlessApiExceptionHandler(
            jsonOptions,
            problemDetailsService,
            creator,
            Options.Create(mappings ?? new HeadlessProblemDetailsOptions()),
            logger ?? NullLogger<HeadlessApiExceptionHandler>.Instance,
            pathRedactors ?? []
        );
    }

    private static AbortedContext _CreateAbortedContext()
    {
        var context = new DefaultHttpContext();
        var lifetime = Substitute.For<IHttpRequestLifetimeFeature>();
        var cts = new CancellationTokenSource();
        cts.Cancel();
        lifetime.RequestAborted.Returns(cts.Token);
        context.Features.Set(lifetime);
        return new AbortedContext { HttpContext = context, Source = cts };
    }

    private sealed class AbortedContext : IAsyncDisposable
    {
        public required HttpContext HttpContext { get; init; }
        public required CancellationTokenSource Source { get; init; }

        public ValueTask DisposeAsync()
        {
            Source.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static ProblemDetailsCreator _CreateRealCreator()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var buildInfo = Substitute.For<IBuildInformationAccessor>();
        buildInfo.GetVersion().Returns("1.0.0");
        buildInfo.GetCommitNumber().Returns("abc123");
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        var apiBehaviorOptions = Options.Create(new ApiBehaviorOptions());
        return new ProblemDetailsCreator(
            timeProvider,
            buildInfo,
            httpContextAccessor,
            apiBehaviorOptions,
            NullErrorDescriptionLocalizer.Instance
        );
    }

    private sealed class StartedResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted => true;

        public void OnStarting(Func<object, Task> callback, object state) { }

        public void OnCompleted(Func<object, Task> callback, object state) { }
    }

    private sealed class MutableResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; set; }

        public void OnStarting(Func<object, Task> callback, object state) { }

        public void OnCompleted(Func<object, Task> callback, object state) { }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add(new LogEntry(logLevel, eventId, exception, formatter(state, exception)));
        }

        public sealed record LogEntry(LogLevel Level, EventId EventId, Exception? Exception, string Message);
    }
}
