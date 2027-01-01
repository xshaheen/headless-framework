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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using HeadlessApiExceptionHandler = Headless.Api.HeadlessApiExceptionHandler;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Tests;

public sealed class HeadlessApiExceptionHandlerTests : TestBase
{
    [Theory]
    [InlineData("unknown")]
    [InlineData("unwrapped-unique-violation")]
    [InlineData("non-abort-cancellation")]
    public async Task should_return_false_for_unhandled_exceptions(string scenario)
    {
        // given - unknown, unwrapped EF provider errors, and non-abort OCEs are left to the next handler
        var harness = _CreateHarness();
        Exception exception = scenario switch
        {
            "unknown" => new InvalidOperationException("not framework-known"),
            "unwrapped-unique-violation" => new Tests.Fakes.SqlStateDbException("23505"),
            "non-abort-cancellation" => new OperationCanceledException(),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };

        // when
        var result = await harness.Handler.TryHandleAsync(new DefaultHttpContext(), exception, AbortToken);

        // then
        result.Should().BeFalse();
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Theory]
    [InlineData(
        "missing-tenant",
        StatusCodes.Status403Forbidden,
        HeadlessProblemDetailsConstants.Titles.Forbidden,
        "error",
        TenancyErrors.Codes.TenantRequired,
        null
    )]
    [InlineData("conflict", StatusCodes.Status409Conflict, null, "error", "conflict_code", null)]
    [InlineData(
        "db-concurrency",
        StatusCodes.Status409Conflict,
        null,
        "error",
        GeneralErrors.Codes.ConcurrencyFailure,
        5003
    )]
    [InlineData("validation", StatusCodes.Status422UnprocessableEntity, null, "errors", null, null)]
    [InlineData("entity-not-found", StatusCodes.Status404NotFound, null, "error", "user:not_found", null)]
    [InlineData("not-implemented", StatusCodes.Status501NotImplemented, null, null, null, null)]
    [InlineData(
        "if-match-required",
        StatusCodes.Status428PreconditionRequired,
        HeadlessProblemDetailsConstants.Titles.PreconditionRequired,
        "error",
        GeneralErrors.Codes.IfMatchRequired,
        null
    )]
    [InlineData(
        "if-match-invalid",
        StatusCodes.Status400BadRequest,
        HeadlessProblemDetailsConstants.Titles.BadRequest,
        "error",
        GeneralErrors.Codes.IfMatchInvalid,
        null
    )]
    [InlineData(
        "precondition-failed",
        StatusCodes.Status412PreconditionFailed,
        HeadlessProblemDetailsConstants.Titles.PreconditionFailed,
        "error",
        CommonErrorCodes.PreconditionFailed,
        null
    )]
    public async Task should_map_known_exceptions_to_expected_status_and_problem_details(
        string scenario,
        int expectedStatus,
        string? expectedTitle,
        string? expectedExtensionKey,
        string? expectedErrorCode,
        int? expectedWarningLogEventId
    )
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        Exception exception = scenario switch
        {
            "missing-tenant" => new MissingTenantContextException(),
            "conflict" => Error.Conflict("conflict_code", "conflict description"),
            "db-concurrency" => new DbUpdateConcurrencyException("Concurrency conflict"),
            "validation" => new FluentValidation.ValidationException([
                new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" },
            ]),
            "entity-not-found" => Error.NotFound("user:not_found", "The user does not exist."),
            "not-implemented" => new NotImplementedException(),
            "if-match-required" => new IfMatchRequiredException(),
            "if-match-invalid" => new IfMatchInvalidException(),
            "precondition-failed" => Error.PreconditionFailed(),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, expectedStatus);

        if (expectedTitle is not null)
        {
            problem.Title.Should().Be(expectedTitle);
        }

        if (expectedExtensionKey is not null)
        {
            problem.Extensions.Should().ContainKey(expectedExtensionKey);
        }

        if (expectedErrorCode is not null)
        {
            problem
                .Extensions["error"]
                .Should()
                .BeOfType<ProblemDetailsError>()
                .Which.Code.Should()
                .Be(expectedErrorCode);
        }

        if (expectedWarningLogEventId.HasValue)
        {
            harness
                .Logger.Entries.Should()
                .Contain(e => e.EventId.Id == expectedWarningLogEventId.Value && e.Level == LogLevel.Warning);
        }
    }

    // The precondition exceptions promise their message stays in server logs; the body carries only the descriptor.
    [Theory]
    [InlineData("if-match-required")]
    [InlineData("if-match-invalid")]
    [InlineData("precondition-failed")]
    public async Task should_keep_a_precondition_exception_message_out_of_the_problem(string scenario)
    {
        // given
        const string message = "order 42 is stored at revision 7";
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        Exception exception = scenario switch
        {
            "if-match-required" => new IfMatchRequiredException(message),
            "if-match-invalid" => new IfMatchInvalidException(message),
            "precondition-failed" => new PreconditionFailedException(Error.PreconditionFailed(), message),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };

        // when
        _ = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        var problem = harness.Written.Should().ContainSingle().Subject;
        problem.Detail.Should().NotContain(message);
        problem.Title.Should().NotContain(message);
        problem
            .Extensions.Values.OfType<ProblemDetailsError>()
            .Should()
            .AllSatisfy(error => error.Message.Should().NotContain(message));
    }

    // A stale If-Match tag is the precondition the request sent evaluating to false, so it is a 412, not a conflict.
    [Theory]
    [InlineData(true, StatusCodes.Status412PreconditionFailed)]
    [InlineData(false, StatusCodes.Status409Conflict)]
    public async Task should_answer_a_concurrency_failure_by_whether_the_request_sent_an_if_match_tag(
        bool sentIfMatch,
        int expectedStatus
    )
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        if (sentIfMatch)
        {
            httpContext.Features.Set(IfMatchTagAccepted.Instance);
        }

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new DbUpdateConcurrencyException("Concurrency conflict"),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, expectedStatus);

        if (sentIfMatch)
        {
            problem
                .Extensions["error"]
                .Should()
                .BeOfType<ProblemDetailsError>()
                .Which.Code.Should()
                .Be(CommonErrorCodes.PreconditionFailed);
        }
        else
        {
            problem
                .Extensions["error"]
                .Should()
                .BeOfType<ProblemDetailsError>()
                .Which.Code.Should()
                .Be(GeneralErrors.Codes.ConcurrencyFailure);
        }

        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5003 && e.Level == LogLevel.Warning);
    }

    // The shape each provider throws: Npgsql's EF Core provider reports both failures as a lost concurrency check, SQL
    // Server's wraps them in its save failure and its default strategy wraps that again, and a statement outside
    // SaveChanges throws the driver's own exception.
    public static TheoryData<string, string, string, bool> TransactionConflicts
    {
        get
        {
            (string Shape, string Provider, string Code)[] conflicts =
            [
                ("concurrency", "postgresql", "40001"),
                ("concurrency", "postgresql", "40P01"),
                ("save", "sqlserver", "1205"),
                ("save", "sqlserver", "3960"),
                ("strategy", "sqlserver", "1205"),
                ("driver", "postgresql", "40001"),
                ("driver", "postgresql", "40P01"),
                ("driver", "sqlserver", "1205"),
                ("driver", "sqlite", "5"),
            ];
            var data = new TheoryData<string, string, string, bool>();

            foreach (var (shape, provider, code) in conflicts)
            {
                data.Add(shape, provider, code, p4: true);
                data.Add(shape, provider, code, p4: false);
            }

            return data;
        }
    }

    private static Exception _CreateTransactionConflict(string shape, string provider, string code)
    {
        var fault = _CreateProviderException(provider, code);

        return shape switch
        {
            "concurrency" => new DbUpdateConcurrencyException("save failed", fault),
            "save" => new DbUpdateException("save failed", fault),
            "strategy" => new InvalidOperationException(
                "likely due to a transient failure",
                new DbUpdateException("save failed", fault)
            ),
            _ => fault,
        };
    }

    // The database rolled the write back without judging the If-Match tag, so it is a conflict either way.
    [Theory]
    [MemberData(nameof(TransactionConflicts))]
    public async Task should_answer_409_to_a_deadlock_or_serialization_failure_with_or_without_an_if_match_tag(
        string shape,
        string provider,
        string code,
        bool sentIfMatch
    )
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        if (sentIfMatch)
        {
            httpContext.Features.Set(IfMatchTagAccepted.Instance);
        }

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            _CreateTransactionConflict(shape, provider, code),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status409Conflict)
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Code.Should()
            .Be(GeneralErrors.Codes.ConcurrencyFailure);
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5003 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_keep_the_application_mapping_of_an_exception_that_wraps_a_deadlock()
    {
        // given
        var mappings = new HeadlessProblemDetailsOptions().MapException<LedgerException>(
            StatusCodes.Status402PaymentRequired
        );
        var harness = _CreateHarness(mappings: mappings);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new LedgerException(_CreateProviderException("postgresql", "40P01")),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status402PaymentRequired);
    }

    private sealed class LedgerException(Exception innerException) : Exception("posting failed", innerException);

    // A stale versioned write (Settings, Features, Permissions, or consumer stores) answers 412 when RequireIfMatch
    // accepted an If-Match tag, and preserves the module's g:*_version_mismatch descriptor as 409 otherwise.
    [Theory]
    [InlineData("g:setting_version_mismatch", true, StatusCodes.Status412PreconditionFailed)]
    [InlineData("g:setting_version_mismatch", false, StatusCodes.Status409Conflict)]
    [InlineData("g:feature_version_mismatch", true, StatusCodes.Status412PreconditionFailed)]
    [InlineData("g:feature_version_mismatch", false, StatusCodes.Status409Conflict)]
    [InlineData("g:permission_version_mismatch", true, StatusCodes.Status412PreconditionFailed)]
    [InlineData("g:permission_version_mismatch", false, StatusCodes.Status409Conflict)]
    public async Task should_answer_version_mismatch_by_whether_the_request_sent_an_if_match_tag(
        string moduleCode,
        bool sentIfMatch,
        int expectedStatus
    )
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        if (sentIfMatch)
        {
            httpContext.Features.Set(IfMatchTagAccepted.Instance);
        }

        var descriptor = new ConflictError(moduleCode, "The version changed.");

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new VersionMismatchException(descriptor),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, expectedStatus);

        if (sentIfMatch)
        {
            problem
                .Extensions["error"]
                .Should()
                .BeOfType<ProblemDetailsError>()
                .Which.Code.Should()
                .Be(CommonErrorCodes.PreconditionFailed);
        }
        else
        {
            problem.Extensions["error"].Should().BeOfType<ProblemDetailsError>().Which.Code.Should().Be(moduleCode);
        }
    }

    [Fact]
    public async Task should_describe_missing_tenant_context_in_the_culture_of_each_request()
    {
        // given
        var harness = _CreateHarness();
        var originalUiCulture = CultureInfo.CurrentUICulture;

        // when: the first request runs under English, the next under Arabic
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            await harness.Handler.TryHandleAsync(
                new DefaultHttpContext(),
                new MissingTenantContextException(),
                AbortToken
            );

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            await harness.Handler.TryHandleAsync(
                new DefaultHttpContext(),
                new MissingTenantContextException(),
                AbortToken
            );
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }

        // then
        harness.Written.Should().HaveCount(2);
        var arabicDescription = TenancyErrors.TenantRequired(CultureInfo.GetCultureInfo("ar")).Message;
        harness.Written[1].Detail.Should().Be(arabicDescription);
        harness
            .Written[1]
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Message.Should()
            .Be(arabicDescription);
        harness.Written[1].Detail.Should().NotBe(harness.Written[0].Detail);
    }

    [Fact]
    public async Task should_describe_exception_in_request_culture_after_localization_has_unwound()
    {
        // given - request localization chose Arabic, but the exception has unwound past it, so the flow is
        // back on the server's English culture when the handler runs
        var harness = _CreateHarness();
        var arabic = CultureInfo.GetCultureInfo("ar");
        var english = CultureInfo.GetCultureInfo("en");
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(arabic), provider: null)
        );
        using var serverCulture = CultureHelper.Use(english);

        // when
        await harness.Handler.TryHandleAsync(httpContext, new IfMatchRequiredException(), AbortToken);

        // then
        var arabicDescription = GeneralErrors.IfMatchRequired(arabic).Message;
        var written = harness.Written.Should().ContainSingle().Subject;
        written.Detail.Should().Be(arabicDescription);
        written
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Message.Should()
            .Be(arabicDescription);
        CultureInfo.CurrentUICulture.Should().Be(english, "the request culture applies only while the handler runs");
    }

    [Fact]
    public async Task should_describe_a_lock_timeout_in_the_request_culture_when_it_was_thrown_in_another()
    {
        // given - the timeout surfaced from work that runs in the server's culture
        var harness = _CreateHarness();
        var arabic = CultureInfo.GetCultureInfo("ar");
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(arabic), provider: null)
        );
        using var serverCulture = CultureHelper.Use(CultureInfo.GetCultureInfo("en"));
        var exception = new LockAcquisitionTimeoutException("wallet");

        // when
        await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        var arabicDescription = DistributedLockErrors.ResourceBusy(arabic).Message;
        harness.Written.Should().ContainSingle().Which.Detail.Should().Be(arabicDescription);
        exception.Error.Message.Should().NotBe(arabicDescription, "the server's culture applies outside the handler");
    }

    [Theory]
    [InlineData(1500, 2)]
    [InlineData(0, 1)]
    public async Task should_map_rate_limited_exception_to_429_with_retry_after_header(
        int retryAfterMilliseconds,
        int expectedSeconds
    )
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var error = new RateLimitedError(
            "otp_attempts_exceeded",
            "Too many codes.",
            TimeSpan.FromMilliseconds(retryAfterMilliseconds)
        );
        Exception exception = error;

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status429TooManyRequests);
        httpContext
            .Response.Headers.RetryAfter.ToString()
            .Should()
            .Be(expectedSeconds.ToString(CultureInfo.InvariantCulture));
        problem.Extensions["retryAfter"].Should().Be(expectedSeconds);
        problem.Extensions["error"].Should().Be(ProblemDetailsError.From(error));
        problem.Detail.Should().Be(error.Message);
    }

    [Fact]
    public async Task should_write_the_same_problem_for_a_thrown_failure_as_for_the_returned_error_of_its_kind()
    {
        // given - one creator for both paths, so its frozen clock and build info cannot differ between them
        var creator = _CreateRealCreator();
        var mappings = new HeadlessProblemDetailsOptions().MapError<QuotaError>(StatusCodes.Status402PaymentRequired);
        const string code = "app:session_expired";
        const string message = "Your session expired.";
        var failures = new[] { new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" } };
        var fieldErrors = FluentValidation.HeadlessFluentValidationExtensions.ToValidationErrors(failures);
        Error[] errors =
        [
            Error.NotFound("order:not_found", "The order does not exist."),
            Error.Unauthenticated(),
            Error.Unauthenticated(code, message),
            Error.Forbidden(code, message),
            Error.Conflict(code, message),
            Error.Validation(fieldErrors),
            Error.PreconditionFailed(),
            Error.PreconditionFailed(code, message),
            new RateLimitedError(code, message, TimeSpan.FromSeconds(15)) { Limit = 3, WindowSeconds = 60 },
            Error.Unavailable(),
            new UnavailableError(code, message) { RetryAfter = TimeSpan.FromSeconds(15) },
            new InvalidRequestError(code, message),
            new QuotaError(),
        ];
        (Exception Thrown, Error Returned)[] pairs =
        [
            .. errors.Select(error => ((Exception)error, error)),
            // Exceptions with a base class or a source of their own answer as the error they stand for.
            (new FluentValidation.ValidationException(failures), Error.Validation(fieldErrors)),
            (new LockAcquisitionTimeoutException("wallet"), DistributedLockErrors.ResourceBusy()),
            (new MissingTenantContextException(), TenancyErrors.TenantRequired()),
            (new CrossTenantWriteException("Order", "Modified"), TenancyErrors.CrossTenantWrite()),
        ];

        foreach (var (thrown, returned) in pairs)
        {
            var harness = _CreateHarness(creator: creator, mappings: mappings);
            var httpContext = new DefaultHttpContext();

            // when
            await harness.Handler.TryHandleAsync(httpContext, thrown, AbortToken);

            // then
            var expected = ErrorProblemDetails.Create(
                returned,
                creator,
                mappings,
                out var expectedRetryAfter,
                out var expectedNoStore
            );
            httpContext.Response.StatusCode.Should().Be(expected.Status, thrown.GetType().Name);
            harness.Written.Should().ContainSingle().Which.Should().BeEquivalentTo(expected, thrown.GetType().Name);

            if (expectedRetryAfter is { } seconds)
            {
                httpContext
                    .Response.Headers.RetryAfter.ToString()
                    .Should()
                    .Be(seconds.ToString(CultureInfo.InvariantCulture), thrown.GetType().Name);
            }
            else
            {
                httpContext.Response.Headers.RetryAfter.Should().BeEmpty(thrown.GetType().Name);
            }

            if (expectedNoStore)
            {
                httpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store", thrown.GetType().Name);
            }
            else
            {
                httpContext.Response.Headers.CacheControl.Should().BeEmpty(thrown.GetType().Name);
            }
        }
    }

    private sealed record QuotaError() : ConflictError("app:quota", "The quota is used up.");

    [Fact]
    public async Task should_answer_an_exception_the_application_mapped_with_its_status_and_description()
    {
        // given - the base type is mapped, so the derived exception the service throws takes the mapping
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired,
            e => new ConflictError("billing:declined", e.Reason)
        );
        var harness = _CreateHarness(mappings: mappings);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new CardDeclinedException("The card was declined."),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var written = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status402PaymentRequired);
        written.Detail.Should().Be("The card was declined.");
        written.Extensions["error"].Should().BeOfType<ProblemDetailsError>().Which.Code.Should().Be("billing:declined");
    }

    [Fact]
    public async Task should_write_only_the_standard_fields_for_a_mapped_exception_without_a_description()
    {
        // given
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired
        );
        var harness = _CreateHarness(mappings: mappings);
        var httpContext = new DefaultHttpContext();

        // when
        await harness.Handler.TryHandleAsync(httpContext, new CardDeclinedException("secret detail"), AbortToken);

        // then - the exception's own message stays in the logs
        var written = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status402PaymentRequired);
        written.Extensions.Should().NotContainKey("error");
        written.Detail.Should().NotBe("secret detail");
    }

    [Fact]
    public async Task should_leave_an_exception_no_mapping_covers_to_the_next_handler()
    {
        // given
        var mappings = new HeadlessProblemDetailsOptions().MapException<PaymentException>(
            StatusCodes.Status402PaymentRequired
        );
        var harness = _CreateHarness(mappings: mappings);

        // when
        var result = await harness.Handler.TryHandleAsync(
            new DefaultHttpContext(),
            new InvalidOperationException("not mapped"),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    private class PaymentException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    private sealed class CardDeclinedException(string reason) : PaymentException(reason);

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
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new DbUpdateException("save failed", _CreateProviderException(provider, code)),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status409Conflict);
        // the provider message can carry the duplicate value, so neither the exception nor its text is logged
        harness
            .Logger.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5013 && e.Level == LogLevel.Warning)
            .Which.Exception.Should()
            .BeNull();
        problem
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Code.Should()
            .Be("g:unique_violation");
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
        var harness = _CreateHarness();

        // when
        var result = await harness.Handler.TryHandleAsync(
            new DefaultHttpContext(),
            new DbUpdateException("save failed", _CreateProviderException(provider, code)),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_map_lock_acquisition_timeout_to_503_resource_busy_without_retry_after_or_resource_name()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new LockAcquisitionTimeoutException("Wallet:secret-42"),
            AbortToken
        );

        // then — contention on the server, no invented Retry-After, and the resource name stays in the logs
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        httpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        problem.Extensions.Should().NotContainKey("retryAfter");
        problem
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Code.Should()
            .Be(DistributedLockErrors.Codes.ResourceBusy);
        problem.Detail.Should().NotContain("secret-42");
        problem
            .Extensions.Values.OfType<ProblemDetailsError>()
            .Should()
            .AllSatisfy(e => e.Message.Should().NotContain("secret-42"));
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5016 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_map_unavailable_to_503_with_no_store_and_without_retry_after()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var error = new UnavailableError("otp_unavailable", "Codes cannot be sent right now.");
        var exception = error.ToException(
            new InvalidOperationException("redis-prod-01:6379 refused the connection"),
            "The OTP store is unavailable."
        );

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        var written = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        written.Extensions["error"].Should().Be(ProblemDetailsError.From(error));
        written.Detail.Should().Be(error.Message);
        written.Detail.Should().NotContain("redis-prod-01");
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5016 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_map_tenant_mismatch_to_403_without_either_tenant_id()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new TenantMismatchException("charity-b", "charity-a"),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var written = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status403Forbidden);
        written
            .Extensions["error"]
            .Should()
            .BeOfType<ProblemDetailsError>()
            .Which.Code.Should()
            .Be(TenancyErrors.Codes.TenantMismatch);
        written.Detail.Should().NotContain("charity-a").And.NotContain("charity-b");
    }

    public static TheoryData<string, int, LogLevel> AnsweredWithoutAnEntryOfTheirOwn =>
        new()
        {
            { "conflict", StatusCodes.Status409Conflict, LogLevel.Debug },
            { "version-mismatch-with-if-match", StatusCodes.Status412PreconditionFailed, LogLevel.Debug },
            { "if-match-required", StatusCodes.Status428PreconditionRequired, LogLevel.Debug },
            { "if-match-invalid", StatusCodes.Status400BadRequest, LogLevel.Debug },
            { "validation", StatusCodes.Status422UnprocessableEntity, LogLevel.Debug },
            { "mapped-402", StatusCodes.Status402PaymentRequired, LogLevel.Debug },
            { "mapped-502", StatusCodes.Status502BadGateway, LogLevel.Warning },
            { "not-implemented", StatusCodes.Status501NotImplemented, LogLevel.Warning },
        };

    // ASP.NET Core logs nothing for an exception an IExceptionHandler answered, so this entry is the only record of why.
    [Theory]
    [MemberData(nameof(AnsweredWithoutAnEntryOfTheirOwn))]
    public async Task should_log_an_answered_exception_once_by_the_severity_of_its_status(
        string scenario,
        int expectedStatus,
        LogLevel expectedLevel
    )
    {
        // given
        var mappings = new HeadlessProblemDetailsOptions();
        if (scenario.StartsWith("mapped-", StringComparison.Ordinal))
        {
            mappings.MapException<LedgerException>(expectedStatus);
        }

        var harness = _CreateHarness(mappings: mappings);
        var httpContext = new DefaultHttpContext();
        if (string.Equals(scenario, "version-mismatch-with-if-match", StringComparison.Ordinal))
        {
            httpContext.Features.Set(IfMatchTagAccepted.Instance);
        }

        var exception = _CreateAnsweredException(scenario);

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, expectedStatus);
        var entry = harness.Logger.Entries.Should().ContainSingle().Subject;
        entry.EventId.Id.Should().Be(5017);
        entry.Level.Should().Be(expectedLevel);
        entry.Exception.Should().BeSameAs(exception);
    }

    private static Exception _CreateAnsweredException(string scenario)
    {
        return scenario switch
        {
            "conflict" => new ConflictException(
                new ConflictError("orders:shipped", "The order has shipped."),
                "Order 42 has shipped.",
                new InvalidOperationException("cause")
            ),
            "version-mismatch-with-if-match" => new VersionMismatchException(
                new ConflictError("g:setting_version_mismatch", "The version changed.")
            ),
            "if-match-required" => new IfMatchRequiredException(),
            "if-match-invalid" => new IfMatchInvalidException(),
            "validation" => new FluentValidation.ValidationException([new ValidationFailure("Name", "Required")]),
            "mapped-402" or "mapped-502" => new LedgerException(new InvalidOperationException("cause")),
            "not-implemented" => new NotImplementedException("later"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };
    }

    [Fact]
    public async Task should_log_an_answered_exception_when_the_client_accepts_no_json()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = "text/html";
        var exception = new NotImplementedException("later");

        // when
        await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        harness.Written.Should().BeEmpty();
        harness.Logger.Entries.Should().ContainSingle(e => e.EventId.Id == 5017 && e.Exception == exception);
    }

    [Fact]
    public async Task should_not_log_a_second_entry_for_an_exception_with_its_own()
    {
        // given
        Exception[] exceptions =
        [
            new UnavailableException(new UnavailableError("billing:down", "Billing is down.")),
            new MissingTenantContextException(),
            new DbUpdateConcurrencyException("stale"),
            new DbUpdateException("save failed", _CreateProviderException("sqlserver", "2627")),
            new LedgerException(_CreateProviderException("postgresql", "40P01")),
            new TimeoutException("timed out"),
            _CreateDatabaseTimeout("postgresql"),
            _CreateDatabaseTimeout("sqlserver"),
            new BadHttpRequestException("unreadable"),
            _CreateFormLimitException(),
        ];

        foreach (var exception in exceptions)
        {
            var harness = _CreateHarness();

            // when
            var result = await harness.Handler.TryHandleAsync(new DefaultHttpContext(), exception, AbortToken);

            // then
            result.Should().BeTrue();
            harness.Logger.Entries.Should().NotBeEmpty().And.NotContain(e => e.EventId.Id == 5017);
        }
    }

    [Fact]
    public async Task should_map_timeout_exception_to_503_without_retry_after_and_log_5004()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new TimeoutException("timed out"), AbortToken);

        // then - a dependency that timed out on the server, not a client that was slow to send (408)
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        problem.Extensions.Should().NotContainKey("retryAfter");
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5004 && e.Level == LogLevel.Warning);
    }

    // Neither driver throws a TimeoutException: Npgsql wraps one, and SqlClient reports error -2.
    [Theory]
    [InlineData("postgresql", false)]
    [InlineData("postgresql", true)]
    [InlineData("sqlserver", false)]
    [InlineData("sqlserver", true)]
    public async Task should_answer_a_database_timeout_as_a_timeout_exception(string provider, bool duringSave)
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var exception = _CreateDatabaseTimeout(provider);
        if (duringSave)
        {
            exception = new DbUpdateException("save failed", exception);
        }

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.Should().BeEmpty();
        harness.Logger.Entries.Should().ContainSingle(e => e.EventId.Id == 5004 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task should_keep_the_application_mapping_of_an_exception_that_wraps_a_database_timeout()
    {
        // given
        var mappings = new HeadlessProblemDetailsOptions().MapException<LedgerException>(
            StatusCodes.Status402PaymentRequired
        );
        var harness = _CreateHarness(mappings: mappings);
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new LedgerException(_CreateDatabaseTimeout("postgresql")),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status402PaymentRequired);
    }

    private static Exception _CreateDatabaseTimeout(string provider)
    {
        return provider switch
        {
            "postgresql" => new Tests.Fakes.TimedOutDbException(),
            "sqlserver" => new Microsoft.Data.SqlClient.SqlException(-2),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, message: null),
        };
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
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();

        // when
        var result = await harness.Handler.TryHandleAsync(
            httpContext,
            new BadHttpRequestException(sentinel, statusCode),
            AbortToken
        );

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, statusCode);
        problem.Title.Should().Be(expectedTitle);
        problem.Detail.Should().NotBeNull().And.NotContain(sentinel);

        // the reason the body leaves out reaches the log instead
        harness
            .Logger.Entries.Should()
            .Contain(e =>
                e.EventId.Id == 5015
                && e.Level == LogLevel.Debug
                && e.Exception is BadHttpRequestException
                && string.Equals(e.Exception.Message, sentinel, StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData("unwrapped")]
    [InlineData("wrapped-by-minimal-api")]
    public async Task should_map_a_form_over_its_limits_to_413_without_the_exception_message(string scenario)
    {
        // given - the form reader's own limit error, thrown directly or wrapped in the 400 a Minimal API throws
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var formLimit = _CreateFormLimitException();
        Exception exception = scenario switch
        {
            "unwrapped" => formLimit,
            "wrapped-by-minimal-api" => new BadHttpRequestException(
                "Failed to read parameter from the request body as form.",
                StatusCodes.Status400BadRequest,
                formLimit
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        var problem = _AssertWrittenProblem(harness, httpContext, StatusCodes.Status413PayloadTooLarge);
        problem.Title.Should().Be(HeadlessProblemDetailsConstants.Titles.PayloadTooLarge);
        problem.Detail.Should().Be(ApiMessagesText.Problem.PayloadTooLarge());
        harness
            .Logger.Entries.Should()
            .Contain(e => e.EventId.Id == 5015 && e.Level == LogLevel.Debug && e.Exception == exception);
    }

    [Fact]
    public async Task should_leave_an_invalid_data_exception_the_application_throws_to_the_next_handler()
    {
        // given - a BCL type the application can throw for its own reasons
        var harness = _CreateHarness();

        // when
        var result = await harness.Handler.TryHandleAsync(
            new DefaultHttpContext(),
            new InvalidDataException("The archive is corrupt."),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_keep_400_for_a_bad_request_wrapping_a_malformed_form()
    {
        // given - the form reader's error for a malformed form, not one over its limits
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var exception = new BadHttpRequestException(
            "Failed to read parameter from the request body as form.",
            StatusCodes.Status400BadRequest,
            new InvalidDataException("Missing content-type boundary.")
        );

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_keep_413_without_a_body_when_the_client_takes_no_json()
    {
        // given - a browser form post that accepts only HTML
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = "text/html";

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, _CreateFormLimitException(), AbortToken);

        // then - left to the host's error page with the request's status, not a 500, and logged as a client error
        result.Should().BeFalse();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
        harness
            .Logger.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5015)
            .Which.Level.Should()
            .Be(LogLevel.Debug);
    }

    private static InvalidDataException _CreateFormLimitException()
    {
        try
        {
            using var reader = new FormReader("a=1&b=2&c=3") { ValueCountLimit = 2 };
            reader.ReadForm();
        }
        catch (InvalidDataException e)
        {
            return e;
        }

        throw new InvalidOperationException("The form reader accepted a form over its value count limit.");
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("inner")]
    [InlineData("aggregate-non-first")]
    [InlineData("aggregate-nested-non-first")]
    public async Task should_map_canceled_exceptions_to_499_with_no_body_when_request_aborted(string scenario)
    {
        // given - includes non-first and nested aggregate children to ensure recursive unwrapping
        var harness = _CreateHarness();
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        await using var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;
        Exception exception = scenario switch
        {
            "direct" => new OperationCanceledException(),
            "inner" => new InvalidOperationException("outer", new OperationCanceledException("inner")),
            "aggregate-non-first" => new AggregateException(
                new InvalidOperationException("first inner is not cancellation"),
                new OperationCanceledException("second inner is cancellation")
            ),
            "aggregate-nested-non-first" => new AggregateException(
                new InvalidOperationException("first"),
                new InvalidOperationException("second wraps cancellation", new OperationCanceledException())
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, message: null),
        };

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
        responseBody.Length.Should().Be(0);
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_event_id_5002_and_add_activity_event_when_request_aborted()
    {
        // given
        var harness = _CreateHarness();
        await using var aborted = _CreateAbortedContext();
        var httpContext = aborted.HttpContext;
        using var activity = new Activity("TestActivity");
        activity.Start();
        var activityFeature = Substitute.For<IHttpActivityFeature>();
        activityFeature.Activity.Returns(activity);
        httpContext.Features.Set(activityFeature);

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new OperationCanceledException(), AbortToken);

        // then
        result.Should().BeTrue();
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5002);
        activity
            .Events.Should()
            .ContainSingle(e => string.Equals(e.Name, "Client cancelled the request", StringComparison.Ordinal));
        activity.Stop();
    }

    [Fact]
    public async Task should_return_false_when_canceled_after_response_started()
    {
        // given
        var harness = _CreateHarness();
        await using var aborted = _CreateAbortedContext();
        aborted.HttpContext.Features.Set<IHttpResponseFeature>(new FakeResponseFeature(hasStarted: true));

        // when
        var result = await harness.Handler.TryHandleAsync(
            aborted.HttpContext,
            new OperationCanceledException(),
            AbortToken
        );

        // then
        result.Should().BeFalse();
    }

    [Fact]
    public async Task should_fall_back_to_write_as_json_when_problem_details_service_returns_false()
    {
        // given
        var harness = _CreateHarness(tryWriteResult: false);
        var httpContext = new DefaultHttpContext();
        await using var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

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
            .Be(TenancyErrors.Codes.TenantRequired);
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
        var harness = _CreateHarness(tryWriteResult: false);
        var httpContext = new DefaultHttpContext();
        await using var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        // when
        await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then - response body must not contain any exception-internal content
        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody);
        var body = await reader.ReadToEndAsync(AbortToken);

        body.Should().NotContain("INNER_SECRET_DETAIL");
        body.Should().NotContain("CUSTOM_OUTER_MESSAGE");
        body.Should().NotContain("SENSITIVE_LAYER_TAG");
        body.Should().NotContain("Sensitive.Layer.Tag");
        body.Should().Contain(TenancyErrors.Codes.TenantRequired);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/json;q=0")]
    [InlineData("application/problem+json;q=0")]
    [InlineData("application/problem+json;q=0, */*;q=1")]
    [InlineData("application/json;q=1, application/problem+json;q=0")]
    [InlineData("application/json;q=0, application/problem+json;q=0, */*;q=1")]
    [InlineData("*/*;q=0")]
    public async Task should_return_false_when_accept_header_rejects_problem_json(string acceptHeader)
    {
        // given - Accept-header gate must run BEFORE TryWriteAsync
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = acceptHeader;
        var exception = new MissingTenantContextException();

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then - the host's error page, if any, renders with the failure's status
        result.Should().BeFalse();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        AnsweredFailure.Is(httpContext, exception).Should().BeTrue();
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_keep_the_status_and_headers_of_a_failure_when_the_client_takes_no_json()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Accept = "text/html";
        Exception exception = Error.Unavailable() with { RetryAfter = TimeSpan.FromSeconds(30) };

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeFalse();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        httpContext.Response.Headers.RetryAfter.ToString().Should().Be("30");
        httpContext.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    // The client is still waiting, so a cancellation inside the failure came from the server: a dependency's timeout.
    [Fact]
    public async Task should_answer_a_failure_that_wraps_a_server_side_cancellation_with_its_own_status()
    {
        // given
        var harness = _CreateHarness();
        var httpContext = new DefaultHttpContext();
        var exception = Error
            .Unavailable()
            .ToException(
                new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."),
                "The payment provider timed out."
            );

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, exception, AbortToken);

        // then
        result.Should().BeTrue();
        _AssertWrittenProblem(harness, httpContext, StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task should_log_5007_when_fallback_write_fails()
    {
        // given - TryWriteAsync fails, and WriteAsJsonAsync (the manual fallback) throws
        var harness = _CreateHarness(tryWriteResult: false);
        var httpContext = new DefaultHttpContext();
        await using var failingStream = _CreateFailingBodyStream(new IOException("disk full"));
        httpContext.Response.Body = failingStream;

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5007 && e.Level == LogLevel.Error);
        harness.Logger.Entries.Should().Contain(e => e.Message.Contains("IOException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_return_false_when_fallback_write_is_canceled()
    {
        // given
        var harness = _CreateHarness(tryWriteResult: false);
        var httpContext = new DefaultHttpContext();
        await using var failingStream = _CreateFailingBodyStream(new OperationCanceledException());
        httpContext.Response.Body = failingStream;

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        // Should not log 5007 for cancellation (it has its own catch block)
        harness.Logger.Entries.Should().NotContain(e => e.EventId.Id == 5007);
    }

    [Fact]
    public async Task should_return_false_and_log_event_id_5008_when_primary_writer_throws()
    {
        // given - IProblemDetailsService.TryWriteAsync throws a non-OCE exception
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Any<ProblemDetailsContext>())
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("primary write failure"));
        var harness = _CreateHarness(problemDetailsService: problemDetailsService);

        // when
        var result = await harness.Handler.TryHandleAsync(
            new DefaultHttpContext(),
            new MissingTenantContextException(),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        harness
            .Logger.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5008 && e.Level == LogLevel.Warning)
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_false_and_log_event_id_5009_when_creator_throws()
    {
        // given - IProblemDetailsCreator factory throws while building the ProblemDetails
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .Forbidden(
                detail: Arg.Any<string?>(),
                error: Arg.Is<Error?>(e => e != null && e.Code == TenancyErrors.Codes.TenantRequired)
            )
            .Returns(_ => throw new InvalidOperationException("creator failure"));
        var harness = _CreateHarness(creator: creator);

        // when
        var result = await harness.Handler.TryHandleAsync(
            new DefaultHttpContext(),
            new MissingTenantContextException(),
            AbortToken
        );

        // then
        result.Should().BeFalse();
        harness
            .Logger.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5009 && e.Level == LogLevel.Warning)
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>();
        // Primary writer never invoked because the creator failed before it.
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_5006_via_early_guard_and_skip_try_write_async_when_response_has_started_at_entry()
    {
        // given - response has already started before the handler runs; the early guard must
        // short-circuit before attempting to mutate StatusCode or call TryWriteAsync.
        var harness = _CreateHarness(tryWriteResult: false);
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(new FakeResponseFeature(hasStarted: true));

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        harness
            .Logger.Entries.Should()
            .Contain(e =>
                e.EventId.Id == 5006
                && e.Level == LogLevel.Error
                && e.Message.Contains(nameof(MissingTenantContextException), StringComparison.Ordinal)
            );
        await harness.ProblemDetailsService.DidNotReceive().TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_5006_via_fallback_guard_when_try_write_async_starts_response_then_fails()
    {
        // given - HasStarted is false at entry (early guard passes), but TryWriteAsync flips it to
        // true mid-write and then returns false. The fallback guard must catch this and log 5006.
        var responseFeature = new FakeResponseFeature();
        var problemDetailsService = Substitute.For<IProblemDetailsService>();
        problemDetailsService
            .TryWriteAsync(Arg.Any<ProblemDetailsContext>())
            .Returns(_ =>
            {
                responseFeature.HasStarted = true;
                return ValueTask.FromResult(false);
            });
        var harness = _CreateHarness(problemDetailsService: problemDetailsService);
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(responseFeature);

        // when
        var result = await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        result.Should().BeFalse();
        harness.Logger.Entries.Should().Contain(e => e.EventId.Id == 5006 && e.Level == LogLevel.Error);
        await harness.ProblemDetailsService.Received(1).TryWriteAsync(Arg.Any<ProblemDetailsContext>());
    }

    [Fact]
    public async Task should_log_the_request_path_with_a_declared_credential_replaced()
    {
        // given: a signed-URL style path whose last segment is a credential
        var harness = _CreateHarness(pathRedactors: [new BlobsPathRedactor()]);
        var httpContext = new DefaultHttpContext { Request = { Path = "/blobs/live-token" } };

        // when
        await harness.Handler.TryHandleAsync(httpContext, new MissingTenantContextException(), AbortToken);

        // then
        harness.Logger.Entries.Should().NotBeEmpty();
        harness.Logger.Entries.Should().OnlyContain(e => !e.Message.Contains("live-token", StringComparison.Ordinal));
        harness.Logger.Entries.Should().Contain(e => e.Message.Contains("/blobs/***", StringComparison.Ordinal));
    }

    private sealed class BlobsPathRedactor : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            redacted = path.StartsWith("/blobs/", StringComparison.Ordinal) ? "/blobs/***" : null;

            return redacted is not null;
        }
    }

    private sealed class HandlerHarness(
        HeadlessApiExceptionHandler handler,
        IProblemDetailsService problemDetailsService,
        CapturingLogger<HeadlessApiExceptionHandler> logger,
        List<ProblemDetails> written
    )
    {
        public HeadlessApiExceptionHandler Handler { get; } = handler;
        public IProblemDetailsService ProblemDetailsService { get; } = problemDetailsService;
        public CapturingLogger<HeadlessApiExceptionHandler> Logger { get; } = logger;
        public List<ProblemDetails> Written { get; } = written;
    }

    private static HandlerHarness _CreateHarness(
        bool tryWriteResult = true,
        IProblemDetailsService? problemDetailsService = null,
        IProblemDetailsCreator? creator = null,
        HeadlessProblemDetailsOptions? mappings = null,
        ILogPathRedactor[]? pathRedactors = null
    )
    {
        var written = new List<ProblemDetails>();

        if (problemDetailsService is null)
        {
            problemDetailsService = Substitute.For<IProblemDetailsService>();
            problemDetailsService
                .TryWriteAsync(Arg.Do<ProblemDetailsContext>(c => written.Add(c.ProblemDetails)))
                .Returns(tryWriteResult);
        }

        var logger = new CapturingLogger<HeadlessApiExceptionHandler>();
        var handler = new HeadlessApiExceptionHandler(
            Options.Create(new JsonOptions()),
            problemDetailsService,
            creator ?? _CreateRealCreator(),
            Options.Create(mappings ?? new HeadlessProblemDetailsOptions()),
            logger,
            pathRedactors ?? []
        );

        return new HandlerHarness(handler, problemDetailsService, logger, written);
    }

    private static ProblemDetails _AssertWrittenProblem(
        HandlerHarness harness,
        HttpContext httpContext,
        int expectedStatus
    )
    {
        httpContext.Response.StatusCode.Should().Be(expectedStatus);
        var problem = harness.Written.Should().ContainSingle().Subject;
        problem.Status.Should().Be(expectedStatus);
        return problem;
    }

    private static Stream _CreateFailingBodyStream(Exception failure)
    {
        var stream = Substitute.For<Stream>();
        stream.CanWrite.Returns(true);
        stream
            .WriteAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(failure));
        return stream;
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
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 6, 1, 12, 0, 0, TimeSpan.Zero));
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

    private sealed class FakeResponseFeature(bool hasStarted = false) : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; set; } = hasStarted;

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
