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
            "valued" => (Func<ApiHttpResult<string>>)_GenericEndpoint,
            "unit" => (Func<ApiHttpResult<Success>>)_UnitEndpoint,
            "async-valued" => (Func<Task<ApiHttpResult<string>>>)_GenericAsyncEndpoint,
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
    public void should_apply_error_description_localizer_when_converting_errors()
    {
        // given
        var creator = _CreateLocalizingCreator(new OutOfStockLocalizer());
        var conflict = new ConflictError("app:out_of_stock", "Out of stock.");
        var forbidden = new ForbiddenError(new ErrorDescriptor("app:no_access", "No access."));

        // when
        var conflictResult = conflict.ToHttpResult(_RequestFor(creator));
        var forbiddenResult = forbidden.ToHttpResult(_RequestFor(creator));

        // then
        conflictResult
            .ProblemDetails.Extensions["errors"]
            .Should()
            .BeAssignableTo<IReadOnlyCollection<ErrorDescriptor>>()
            .Which.Should()
            .ContainSingle()
            .Which.Description.Should()
            .Be("نفدت الكمية");

        // a code the localizer does not know keeps its original description
        forbiddenResult
            .ProblemDetails.Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Description.Should()
            .Be("No access.");
    }

    #endregion

    #region Result<T> and Result<Success> Tests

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
        IResult httpResult = (hasValue, isSuccess) switch
        {
            (true, true) => ((Result<string>)"test-value").ToHttpResult(),
            (true, false) => Result<string>.Failure(error).ToHttpResult(),
            (false, true) => ((Result<Success>)Result.Success).ToHttpResult(),
            (false, false) => Result<Success>.Failure(error).ToHttpResult(),
        };

        // then
        httpResult.Should().BeOfType(hasValue ? typeof(ApiHttpResult<string>) : typeof(ApiHttpResult<Success>));
        ((IStatusCodeHttpResult)httpResult).StatusCode.Should().Be(expectedStatus);

        if (hasValue && isSuccess)
        {
            ((IValueHttpResult)httpResult).Value.Should().Be("test-value");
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
            : () => _ = default(Result<Success>).ToHttpResult();

        // then
        action.Should().Throw<InvalidOperationException>();
    }

    #endregion

    #region Error Mapping Tests

    [Theory]
    [InlineData("not-found", StatusCodes.Status404NotFound)]
    [InlineData("validation", StatusCodes.Status422UnprocessableEntity)]
    [InlineData("forbidden", StatusCodes.Status403Forbidden)]
    [InlineData("unauthorized", StatusCodes.Status401Unauthorized)]
    [InlineData("conflict", StatusCodes.Status409Conflict)]
    [InlineData("unknown", StatusCodes.Status409Conflict)]
    public void should_map_error_to_problem_http_result_with_expected_status(string errorCase, int expectedStatus)
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = _CreateErrorCase(errorCase);

        // when
        var httpResult = error.ToHttpResult(_RequestFor(creator));

        // then
        httpResult.Should().BeOfType<ProblemHttpResult>();
        httpResult.StatusCode.Should().Be(expectedStatus);

        if (string.Equals(errorCase, "not-found", StringComparison.Ordinal))
        {
            creator.Received(1).EntityNotFound();
        }
    }

    [Fact]
    public void should_pass_g_forbidden_error_code_to_creator_for_forbidden_error()
    {
        // given — verify the g: prefix is used (framework snake_case convention)
        var creator = _CreateProblemDetailsCreator();
        var error = new ForbiddenError(new ErrorDescriptor(CommonErrorCodes.Forbidden, "Access denied"));

        // when
        _ = error.ToHttpResult(_RequestFor(creator));

        // then
        creator.Received(1).Forbidden(error: Arg.Is<ErrorDescriptor>(e => e.Code == "g:forbidden"));
    }

    [Fact]
    public void should_pass_each_status_default_code_for_message_only_results()
    {
        // given - a client tells a 401, a 403, and a 409 apart by code alone
        var creator = _CreateProblemDetailsCreator();

        // when
        _ = Error.Unauthorized("Session expired").ToHttpResult(_RequestFor(creator));
        _ = Error.Forbidden("Only owners can edit").ToHttpResult(_RequestFor(creator));
        _ = Error.Conflict("Email already exists").ToHttpResult(_RequestFor(creator));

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
        _ = new UnauthorizedError(descriptor).ToHttpResult(_RequestFor(creator));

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
        _ = new ConflictError(errors).ToHttpResult(_RequestFor(creator));

        // then
        creator
            .Received(1)
            .Conflict(Arg.Is<IReadOnlyCollection<ErrorDescriptor>>(actual => actual.SequenceEqual(errors)));
    }

    [Fact]
    public void should_carry_custom_error_metadata_as_descriptor_params_on_conflict()
    {
        // given
        var creator = _CreateProblemDetailsCreator();

        // when
        _ = new OrderLockedError(OrderId: 42).ToHttpResult(_RequestFor(creator));

        // then
        creator
            .Received(1)
            .Conflict(
                Arg.Is<IReadOnlyCollection<ErrorDescriptor>>(actual =>
                    actual.Count == 1
                    && actual.Single().Code == "order:locked"
                    && actual.Single().Params != null
                    && Equals(actual.Single().Params!["orderId"], 42)
                )
            );
    }

    [Fact]
    public void should_pass_validation_errors_dictionary_to_creator()
    {
        // given
        var creator = _CreateProblemDetailsCreator();
        var error = ValidationError.FromFields(
            ("Email", "Email is required"),
            ("Email", "Email format is invalid"),
            ("Name", "Name is required")
        );

        // when
        _ = error.ToHttpResult(_RequestFor(creator));

        // then
        creator
            .Received(1)
            .UnprocessableEntity(
                Arg.Is<IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>>>(d =>
                    d.ContainsKey("Email") && d["Email"].Count == 2 && d.ContainsKey("Name") && d["Name"].Count == 1
                )
            );
    }

    [Fact]
    public void should_map_an_error_the_application_mapped_with_its_status()
    {
        // given
        var request = _RequestFor(_CreateProblemDetailsCreator(), problems =>
            problems.MapError<QuotaError>(StatusCodes.Status429TooManyRequests)
        );

        // when
        var httpResult = new QuotaError().ToHttpResult(request);

        // then
        httpResult.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        httpResult
            .ProblemDetails.Extensions["error"]
            .Should()
            .BeOfType<ErrorDescriptor>()
            .Which.Code.Should()
            .Be("app:quota");
    }

    #endregion

    #region Helper Methods

    private static Error _CreateErrorCase(string errorCase)
    {
        return errorCase switch
        {
            "not-found" => new NotFoundError { Entity = "User", Key = "123" },
            "validation" => ValidationError.FromFields(("Name", "Name is required")),
            "forbidden" => new ForbiddenError(new ErrorDescriptor(CommonErrorCodes.Forbidden, "Access denied")),
            "unauthorized" => UnauthorizedError.Instance,
            "conflict" => new ConflictError("duplicate:email", "Email already exists"),
            "unknown" => new UnmappedError(),
            _ => throw new ArgumentOutOfRangeException(nameof(errorCase), errorCase, message: null),
        };
    }

    private sealed record UnmappedError : CustomError
    {
        public override string Code => "custom:error";

        public override string Message => "Custom error message";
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

    private sealed record QuotaError : CustomError
    {
        public override string Code => "app:quota";

        public override string Message => "The quota is used up.";
    }

    // A request whose services hold the creator under test and, when given, the application's mappings.
    private static HttpContext _RequestFor(
        IProblemDetailsCreator creator,
        Action<HeadlessProblemDetailsOptions>? mappings = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(creator);
        services.Configure(mappings ?? (_ => { }));

        return new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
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
            .Conflict(Arg.Any<IReadOnlyCollection<ErrorDescriptor>>())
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

    private static ApiHttpResult<string> _GenericEndpoint() => throw new NotSupportedException();

    private static Task<ApiHttpResult<string>> _GenericAsyncEndpoint() => throw new NotSupportedException();

    private static ApiHttpResult<Success> _UnitEndpoint() => throw new NotSupportedException();

    #endregion

    private sealed record OrderLockedError(int OrderId) : CustomError
    {
        public override string Code => "order:locked";

        public override string Message => "The order is locked.";

        public override IReadOnlyDictionary<string, object?> Metadata =>
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = OrderId };
    }
}
