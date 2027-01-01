// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Extensions;

public sealed class ResultExtensionsTests : TestBase
{
    #region OpenAPI metadata

    [Theory]
    [InlineData("valued", StatusCodes.Status200OK, true, "application/json")]
    [InlineData("unit", StatusCodes.Status204NoContent, false, "")]
    [InlineData("async-valued", StatusCodes.Status200OK, false, null)]
    public void should_publish_only_the_success_response_metadata(
        string endpointKind,
        int expectedStatus,
        bool assertStringType,
        string? expectedContentType
    )
    {
        // given
        var builder = _CreateEndpointBuilder();
        Delegate endpoint = endpointKind switch
        {
            "valued" => (Func<Results<Ok<string>, ApiErrorHttpResult>>)_GenericEndpoint,
            "unit" => (Func<Results<NoContent, ApiErrorHttpResult>>)_UnitEndpoint,
            "async-valued" => (Func<Task<Results<Ok<string>, ApiErrorHttpResult>>>)_GenericAsyncEndpoint,
            _ => throw new ArgumentOutOfRangeException(nameof(endpointKind), endpointKind, message: null),
        };

        // when
        _ = RequestDelegateFactory.Create(endpoint, new RequestDelegateFactoryOptions { EndpointBuilder = builder });

        // then
        var response = builder.Metadata.OfType<IProducesResponseTypeMetadata>().Should().ContainSingle().Subject;
        response.StatusCode.Should().Be(expectedStatus);

        if (assertStringType)
        {
            response.Type.Should().Be<string>();
        }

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
    public async Task should_apply_error_description_localizer_when_converting_errors()
    {
        // given
        var creator = _CreateLocalizingCreator(new OutOfStockLocalizer());
        var conflict = new ConflictError("app:out_of_stock", "Out of stock.");
        var forbidden = new ForbiddenError("app:no_access", "No access.");

        // when
        var conflictResponse = await _ExecuteAsync(conflict, creator);
        var forbiddenResponse = await _ExecuteAsync(forbidden, creator);

        // then
        var conflictBody = await MinimalApiTestHost.ReadJsonAsync(conflictResponse, AbortToken);
        conflictBody.GetProperty("error").GetProperty("message").GetString().Should().Be("نفدت الكمية");

        // a code the localizer does not know keeps its original message
        var forbiddenBody = await MinimalApiTestHost.ReadJsonAsync(forbiddenResponse, AbortToken);
        forbiddenBody.GetProperty("error").GetProperty("message").GetString().Should().Be("No access.");
    }

    #endregion

    #region Result<T> and Result Tests

    [Theory]
    [InlineData(true, true, StatusCodes.Status200OK)]
    [InlineData(true, false, StatusCodes.Status409Conflict)]
    [InlineData(false, true, StatusCodes.Status204NoContent)]
    [InlineData(false, false, StatusCodes.Status409Conflict)]
    public void should_convert_api_result_to_http_result(bool hasValue, bool isSuccess, int expectedStatus)
    {
        // given
        var error = new ConflictError("test:error", "Test error message");

        // when
        INestedHttpResult httpResult = (hasValue, isSuccess) switch
        {
            (true, true) => ((Result<string>)"test-value").ToHttpResult(),
            (true, false) => Result<string>.Failure(error).ToHttpResult(),
            (false, true) => Result.Success.ToHttpResult(),
            (false, false) => Result.Failure(error).ToHttpResult(),
        };

        // then
        httpResult
            .Should()
            .BeOfType(
                hasValue
                    ? typeof(Results<Ok<string>, ApiErrorHttpResult>)
                    : typeof(Results<NoContent, ApiErrorHttpResult>)
            );
        ((IStatusCodeHttpResult)httpResult.Result).StatusCode.Should().Be(expectedStatus);

        if (hasValue && isSuccess)
        {
            ((IValueHttpResult)httpResult.Result).Value.Should().Be("test-value");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_throw_clear_error_when_mapping_default_result(bool hasValue)
    {
        // when
        Action action = hasValue
            ? () => _ = default(Result<string>).ToHttpResult()
            : () => _ = default(Result).ToHttpResult();

        // then
        action.Should().Throw<InvalidOperationException>();
    }

    #endregion

    #region Error Mapping Tests

    [Theory]
    [InlineData("not-found", StatusCodes.Status404NotFound)]
    [InlineData("invalid-request", StatusCodes.Status400BadRequest)]
    [InlineData("validation", StatusCodes.Status422UnprocessableEntity)]
    [InlineData("forbidden", StatusCodes.Status403Forbidden)]
    [InlineData("unauthenticated", StatusCodes.Status401Unauthorized)]
    [InlineData("conflict", StatusCodes.Status409Conflict)]
    [InlineData("unknown", StatusCodes.Status409Conflict)]
    public async Task should_answer_each_error_kind_with_its_problem_status(string errorCase, int expectedStatus)
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = _CreateErrorCase(errorCase);

        // when
        var httpContext = await _ExecuteAsync(error, creator);

        // then
        httpContext.Response.StatusCode.Should().Be(expectedStatus);
        httpContext.Response.ContentType.Should().StartWith("application/problem+json");

        if (string.Equals(errorCase, "not-found", StringComparison.Ordinal))
        {
            creator.Received(1).EntityNotFound(error: error);
        }
    }

    [Fact]
    public async Task should_pass_g_forbidden_error_code_to_creator_for_forbidden_error()
    {
        // given — verify the g: prefix is used (framework snake_case convention)
        var creator = _CreateProblemDetailsCreator();
        var error = new ForbiddenError(CommonErrorCodes.Forbidden, "Access denied");

        // when
        await _ExecuteAsync(error, creator);

        // then
        creator.Received(1).Forbidden(error: Arg.Is<Error>(e => e.Code == "g:forbidden"));
    }

    [Fact]
    public async Task should_pass_each_status_default_code_for_message_only_results()
    {
        // given - a client tells a 401, a 403, and a 409 apart by code alone
        var creator = _CreateProblemDetailsCreator();

        // when
        await _ExecuteAsync(Error.Unauthenticated(), creator);
        await _ExecuteAsync(Error.Forbidden("Only owners can edit"), creator);
        await _ExecuteAsync(Error.Conflict("Email already exists"), creator);

        // then
        // An error with no reason of its own is left to the creator, which adds the same code in the request's language.
        creator.Received(1).Unauthorized();
        creator.Received(1).Forbidden(error: Arg.Is<Error>(e => e.Code == "g:forbidden"));
        creator.Received(1).Conflict(error: Arg.Is<Error>(e => e.Code == "g:conflict"));
    }

    [Fact]
    public async Task should_preserve_unauthenticated_error_when_mapping_to_401()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = new UnauthenticatedError("auth:expired", "Session expired");

        // when
        await _ExecuteAsync(error, creator);

        // then
        creator.Received(1).Unauthorized(error: error);
    }

    [Fact]
    public async Task should_preserve_conflict_error_when_mapping_to_409()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = new ConflictError("user:duplicate_email", "Email already exists", ("email", "a@b.com"));

        // when
        await _ExecuteAsync(error, creator);

        // then
        creator.Received(1).Conflict(error: error);
    }

    [Fact]
    public async Task should_carry_custom_error_metadata_as_descriptor_params_on_conflict()
    {
        // given
        var creator = _CreateProblemDetailsCreator();

        // when
        await _ExecuteAsync(new OrderLockedError(OrderId: 42), creator);

        // then
        creator
            .Received(1)
            .Conflict(
                error: Arg.Is<Error>(actual =>
                    actual.Code == "order:locked" && actual.Params != null && Equals(actual.Params["orderId"], 42)
                )
            );
    }

    [Fact]
    public async Task should_pass_validation_errors_dictionary_to_creator()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = ValidationError.FromFields(
            ("Email", "Email is required"),
            ("Email", "Email format is invalid"),
            ("Name", "Name is required")
        );

        // when
        await _ExecuteAsync(error, creator);

        // then
        creator
            .Received(1)
            .UnprocessableEntity(
                Arg.Is<IReadOnlyDictionary<string, IReadOnlyList<ValidationError>>>(d =>
                    d.ContainsKey("email") && d["email"].Count == 2 && d.ContainsKey("name") && d["name"].Count == 1
                )
            );
    }

    #endregion

    #region Helper Methods

    private static Error _CreateErrorCase(string errorCase)
    {
        return errorCase switch
        {
            "not-found" => new NotFoundError("user:not_found", "The user does not exist."),
            "invalid-request" => new InvalidRequestError("import:unreadable_file", "The file cannot be read."),
            "validation" => ValidationError.FromFields(("Name", "Name is required")),
            "forbidden" => new ForbiddenError(CommonErrorCodes.Forbidden, "Access denied"),
            "unauthenticated" => Error.Unauthenticated(),
            "conflict" => new ConflictError("duplicate:email", "Email already exists"),
            "unknown" => new UnmappedError(),
            _ => throw new ArgumentOutOfRangeException(nameof(errorCase), errorCase, message: null),
        };
    }

    private sealed record UnmappedError() : ConflictError("custom:error", "Custom error message");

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
        public string? Localize(Error error) =>
            string.Equals(error.Code, "app:out_of_stock", StringComparison.Ordinal) ? "نفدت الكمية" : null;
    }

    // Executes the converted error against a request whose services hold the creator under test.
    private static async Task<HttpContext> _ExecuteAsync(Error error, IProblemDetailsCreator creator)
    {
        await using var services = new ServiceCollection().AddLogging().AddSingleton(creator).BuildServiceProvider();
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);

        await error.ToHttpResult().ExecuteAsync(httpContext);

        return httpContext;
    }

    private static IProblemDetailsCreator _CreateProblemDetailsCreator()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();

        creator
            .BadRequest(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = "Bad Request" });

        creator
            .EntityNotFound(error: Arg.Any<Error?>())
            .Returns(new ProblemDetails { Status = StatusCodes.Status404NotFound, Title = "Entity Not Found" });

        creator
            .UnprocessableEntity(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<ValidationError>>>())
            .Returns(ci => new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "Unprocessable Entity",
            });

        creator
            .Forbidden(error: Arg.Any<Error>())
            .Returns(ci => new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = "Forbidden" });

        creator
            .Unauthorized(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = "Unauthorized" });

        creator
            .Conflict(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(ci => new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = "Conflict" });

        return creator;
    }

    private static RouteEndpointBuilder _CreateEndpointBuilder()
    {
        return new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/api-result"),
            order: 0
        );
    }

    private static Results<Ok<string>, ApiErrorHttpResult> _GenericEndpoint() => throw new NotSupportedException();

    private static Task<Results<Ok<string>, ApiErrorHttpResult>> _GenericAsyncEndpoint() =>
        throw new NotSupportedException();

    private static Results<NoContent, ApiErrorHttpResult> _UnitEndpoint() => throw new NotSupportedException();

    #endregion

    private sealed record OrderLockedError(int OrderId)
        : ConflictError("order:locked", "The order is locked.", ("orderId", OrderId));
}
