// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using FluentValidation;
using Headless.Api;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Filters;

public sealed class ArgumentValidationEndpointFilterTests : TestBase
{
    [Fact]
    public async Task should_answer_422_without_running_the_handler_when_an_argument_is_invalid()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        var handlerCalls = 0;
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/users", (ValidatorFilterTestRequest request) =>
            {
                handlerCalls++;
                return TypedResults.Ok(request.Name);
            });
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"","email":"not-an-email"}""");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        handlerCalls.Should().Be(0);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("errors").TryGetProperty("name", out _).Should().BeTrue();
        body.GetProperty("errors").TryGetProperty("email", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("group")]
    [InlineData("typed")]
    public async Task should_run_a_validator_once_when_the_module_and_the_host_register_it(string filter)
    {
        // given - the module registers a validator for its contract and as itself
        var validator = new CountingValidator();
        await using var services = MinimalApiTestHost.CreateServices(services =>
        {
            services.AddSingleton(validator);
            services.AddSingleton<IValidator<ValidatorFilterTestRequest>>(validator);
            services.AddSingleton<IValidator<ValidatorFilterTestRequest>>(validator);
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        var group = endpoints.MapGroup("/api");

        if (string.Equals(filter, "group", StringComparison.Ordinal))
        {
            group.ValidateArguments();
        }

        var endpoint = group.MapPost("/users", (ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name));

        if (string.Equals(filter, "typed", StringComparison.Ordinal))
        {
            endpoint.Validate<ValidatorFilterTestRequest>();
        }

        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Lamp","email":"a@example.com"}""");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        validator.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("group", "{", "?page=1")]
    [InlineData("typed", "{", "?page=1")]
    [InlineData("group", """{"name":"","email":"not-an-email"}""", "?page=abc")]
    [InlineData("typed", """{"name":"","email":"not-an-email"}""", "?page=abc")]
    public async Task should_leave_a_request_that_failed_to_bind_to_its_own_400(
        string filter,
        string body,
        string query
    )
    {
        // given: ThrowOnBadRequest is off, so ASP.NET Core runs the filters after the failure
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        var handlerCalls = 0;
        var group = endpoints.MapGroup("/api");

        if (string.Equals(filter, "group", StringComparison.Ordinal))
        {
            group.ValidateArguments();
        }

        var endpoint = group.MapPost("/users", (ValidatorFilterTestRequest request, int page) =>
        {
            handlerCalls++;
            return TypedResults.Ok(request.Name + page.ToString(CultureInfo.InvariantCulture));
        });

        if (string.Equals(filter, "typed", StringComparison.Ordinal))
        {
            endpoint.Validate<ValidatorFilterTestRequest>();
        }

        var httpContext = MinimalApiTestHost.CreatePostContext(services, body);
        httpContext.Request.QueryString = new QueryString(query);

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        handlerCalls.Should().Be(0);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body, leaveOpen: true);
        (await reader.ReadToEndAsync(AbortToken)).Should().NotContain("\"errors\"", "no validator ran");
    }

    [Fact]
    public async Task should_answer_400_when_a_typed_filter_gets_no_body_for_an_optional_request()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapPost("/users", (string? tag, ValidatorFilterTestRequest? request) =>
                TypedResults.Ok(request?.Name + tag)
            )
            .Validate<ValidatorFilterTestRequest>();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        httpContext.SetEndpoint(endpoint);

        // when
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("g:invalid_request");
    }

    [Fact]
    public async Task should_answer_400_when_a_typed_filter_gets_no_body_for_an_optional_value_type_request()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices(collection =>
            collection.AddScoped<IValidator<StructFilterRequest>, StructFilterRequestValidator>()
        );
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapPost("/orders", (string? tag, StructFilterRequest? request) => TypedResults.Ok(request?.Name + tag))
            .Validate<StructFilterRequest>();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "null");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        httpContext.SetEndpoint(endpoint);

        // when
        await endpoint.RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("g:invalid_request");
    }

    [Fact]
    public async Task should_validate_nullable_value_type_arguments_and_skip_nullable_mediator_requests()
    {
        // given
        var mediatorValidator = new CountingStructMediatorValidator();
        await using var services = MinimalApiTestHost.CreateServices(collection =>
        {
            collection.AddScoped<IValidator<StructFilterRequest>, StructFilterRequestValidator>();
            collection.AddSingleton<IValidator<StructMediatorRequest>>(mediatorValidator);
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        var group = endpoints.MapGroup("/api").ValidateArguments();
        var handlerCalls = 0;
        group.MapPost(
            "/orders",
            ([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StructFilterRequest? request) =>
            {
                handlerCalls++;
                return TypedResults.Ok(request?.Name ?? "empty");
            }
        );
        group.MapPost(
            "/mediator-orders",
            ([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StructMediatorRequest? request) =>
                TypedResults.Ok(request?.Name ?? "empty")
        );

        var built = endpoints.DataSources.SelectMany(source => source.Endpoints).ToList();
        var ordersEndpoint = built[0];
        var mediatorEndpoint = built[1];

        // when — invalid non-null nullable struct answers 422 without invoking the handler
        var invalidContext = MinimalApiTestHost.CreatePostContext(services, """{"name":""}""");
        await ordersEndpoint.RequestDelegate!(invalidContext);

        // then
        handlerCalls.Should().Be(0);
        invalidContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var errors = (await MinimalApiTestHost.ReadJsonAsync(invalidContext, AbortToken)).GetProperty("errors");
        errors.TryGetProperty("name", out _).Should().BeTrue();

        // when — valid non-null nullable struct reaches the handler
        var validContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"Lamp"}""");
        await ordersEndpoint.RequestDelegate!(validContext);

        // then
        handlerCalls.Should().Be(1);
        validContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        // when — omitted nullable struct is skipped as optional
        var emptyContext = MinimalApiTestHost.CreatePostContext(services, "null");
        await ordersEndpoint.RequestDelegate!(emptyContext);

        // then
        handlerCalls.Should().Be(2);
        emptyContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        // when — nullable value-type mediator request is skipped so sending it does not validate twice
        var mediatorContext = MinimalApiTestHost.CreatePostContext(services, """{"name":""}""");
        await mediatorEndpoint.RequestDelegate!(mediatorContext);

        // then
        mediatorContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        mediatorValidator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_throw_when_the_handler_of_a_typed_filter_takes_no_such_request()
    {
        // given: the left-out tag is null too, and it must not pass for a left-out request
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints.MapPost("/users", (string? tag) => TypedResults.Ok(tag)).Validate<ValidatorFilterTestRequest>();
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "");
        var endpoint = MinimalApiTestHost.SingleEndpoint(endpoints);
        httpContext.SetEndpoint(endpoint);

        // when
        var act = () => endpoint.RequestDelegate!(httpContext);

        // then
        await act.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(ValidatorFilterTestRequest)}*");
    }

    [Fact]
    public async Task should_validate_an_argument_bound_with_as_parameters()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapGet("/users", ([AsParameters] ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name));
        var httpContext = MinimalApiTestHost.CreateHttpContext(services);
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.QueryString = new QueryString("?name=&email=not-an-email");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
    }

    [Fact]
    public async Task should_validate_through_the_typed_validator_contract_and_report_its_failures()
    {
        // given: a validator that answers only the typed IValidator<T>.ValidateAsync, as a hand-written one may
        var validator = Substitute.For<IValidator<ValidatorFilterTestRequest>>();
        validator
            .ValidateAsync(Arg.Any<ValidationContext<ValidatorFilterTestRequest>>(), Arg.Any<CancellationToken>())
            .Returns(
                new FluentValidation.Results.ValidationResult([
                    new FluentValidation.Results.ValidationFailure("name", "Name is taken."),
                ])
            );
        await using var services = MinimalApiTestHost.CreateServices(collection => collection.AddSingleton(validator));
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/users", (ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name));
        var httpContext = MinimalApiTestHost.CreatePostContext(
            services,
            """{"name":"Ada","email":"ada@example.com"}"""
        );

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        await validator
            .Received(1)
            .ValidateAsync(
                Arg.Is<ValidationContext<ValidatorFilterTestRequest>>(context =>
                    context.InstanceToValidate.Name == "Ada"
                ),
                Arg.Any<CancellationToken>()
            );
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var body = await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken);
        body.GetProperty("errors")
            .GetProperty("name")[0]
            .GetProperty("message")
            .GetString()
            .Should()
            .Be("Name is taken.");
    }

    [Fact]
    public async Task should_report_the_failures_of_every_validator_of_every_argument_in_one_422()
    {
        // given: two validated arguments, the body one with two validators, and all three fail
        await using var services = MinimalApiTestHost.CreateServices(collection =>
            collection
                .AddScoped<IValidator<ValidatorFilterTestRequest>, NameRequiredValidator>()
                .AddScoped<IValidator<ValidatorFilterTestRequest>, EmailFormatValidator>()
                .AddScoped<IValidator<PageQuery>, PageQueryValidator>()
        );
        var endpoints = new TestEndpointRouteBuilder(services);
        var handlerCalls = 0;
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/users", (ValidatorFilterTestRequest request, [AsParameters] PageQuery page) =>
            {
                handlerCalls++;
                return TypedResults.Ok(request.Name);
            });
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"name":"","email":"not-an-email"}""");
        httpContext.Request.QueryString = new QueryString("?size=500");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        handlerCalls.Should().Be(0);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var errors = (await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken)).GetProperty("errors");
        errors.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(["name", "email", "size"]);
    }

    [Fact]
    public async Task should_run_the_handler_when_every_argument_is_valid()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/users", (ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name));
        var httpContext = MinimalApiTestHost.CreatePostContext(
            services,
            """{"name":"Ada","email":"ada@example.com"}"""
        );

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task should_skip_an_optional_argument_the_request_left_out()
    {
        // given
        await using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost(
                "/users",
                ([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ValidatorFilterTestRequest? request) =>
                    TypedResults.Ok(request is null)
            );
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public void should_add_no_problem_metadata_to_validated_endpoints()
    {
        // given a group that validates its arguments and an endpoint that validates one type
        using var services = _CreateServices();
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/users", (ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name));
        endpoints
            .MapPost("/single", (ValidatorFilterTestRequest request) => TypedResults.Ok(request.Name))
            .Validate<ValidatorFilterTestRequest>();

        // when
        var built = endpoints.DataSources.SelectMany(source => source.Endpoints).ToList();

        // then the OpenAPI layer documents the 400 and 422 these filters write, so the endpoints carry only the success
        built.Should().HaveCount(2);
        built.Should().AllSatisfy(endpoint => _StatusCodes(endpoint).Should().Equal(StatusCodes.Status200OK));
    }

    [Fact]
    public void should_leave_an_endpoint_without_a_handler_method_unfiltered()
    {
        // given an endpoint built from a request delegate, so it has no handler method to read parameters from
        using var services = _CreateServices();
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/raw"),
            order: 0
        )
        {
            ApplicationServices = services,
        };

        // when
        ArgumentValidationEndpointFilter.Apply(builder);

        // then
        builder.FilterFactories.Should().BeEmpty();
    }

    [Fact]
    public void should_leave_an_endpoint_unfiltered_when_the_container_cannot_answer_service_queries()
    {
        // given
        var builder = new RouteEndpointBuilder(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/users"),
            order: 0
        )
        {
            ApplicationServices = Substitute.For<IServiceProvider>(),
        };
        builder.Metadata.Add(((Func<ValidatorFilterTestRequest, string>)_Handler).Method);

        // when
        ArgumentValidationEndpointFilter.Apply(builder);

        // then
        builder.FilterFactories.Should().BeEmpty();
    }

    private static string _Handler(ValidatorFilterTestRequest request) => request.Name;

    [Fact]
    public async Task should_skip_injected_service_parameters_even_when_a_validator_is_registered()
    {
        // given: a DI service whose type also has a failing IValidator<T>
        await using var services = MinimalApiTestHost.CreateServices(collection =>
        {
            collection.AddSingleton(new InjectedServiceOptions(""));
            collection.AddKeyedSingleton("primary", new InjectedServiceOptions(""));
            collection.AddScoped<IValidator<InjectedServiceOptions>, InjectedServiceOptionsValidator>();
            collection.AddScoped<IValidator<ValidatorFilterTestRequest>, ValidatorFilterTestRequestValidator>();
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost(
                "/users",
                (
                    ValidatorFilterTestRequest request,
                    InjectedServiceOptions inferredService,
                    [FromServices] InjectedServiceOptions explicitService,
                    [FromKeyedServices("primary")] InjectedServiceOptions keyedService
                ) =>
                    TypedResults.Ok(
                        $"{request.Name}:{inferredService.Value}:{explicitService.Value}:{keyedService.Value}"
                    )
            );
        var httpContext = MinimalApiTestHost.CreatePostContext(
            services,
            """{"name":"Ada","email":"ada@example.com"}"""
        );

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task should_validate_explicitly_bound_parameters_even_when_their_type_is_registered_in_di()
    {
        // given: a type registered in DI but explicitly bound from body / AsParameters
        await using var services = MinimalApiTestHost.CreateServices(collection =>
        {
            collection.AddSingleton(new InjectedServiceOptions("from-di"));
            collection.AddSingleton(new PageQuery(10));
            collection.AddScoped<IValidator<InjectedServiceOptions>, InjectedServiceOptionsValidator>();
            collection.AddScoped<IValidator<PageQuery>, PageQueryValidator>();
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost("/explicit", ([FromBody] InjectedServiceOptions body, [AsParameters] PageQuery query) =>
                TypedResults.Ok($"{body.Value}:{query.Size}")
            );
        var httpContext = MinimalApiTestHost.CreatePostContext(services, """{"value":""}""");
        httpContext.Request.QueryString = new QueryString("?size=500");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        var errors = (await MinimalApiTestHost.ReadJsonAsync(httpContext, AbortToken)).GetProperty("errors");
        errors.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(["value", "size"]);
    }

    [Fact]
    public async Task should_skip_special_aspnetcore_parameters_even_when_validators_are_registered()
    {
        // given
        await using var services = MinimalApiTestHost.CreateServices(collection =>
        {
            collection.AddScoped<IValidator<HttpContext>>(_ => new AlwaysFailingValidator<HttpContext>());
            collection.AddScoped<IValidator<System.Security.Claims.ClaimsPrincipal>>(
                _ => new AlwaysFailingValidator<System.Security.Claims.ClaimsPrincipal>()
            );
            collection.AddScoped<IValidator<CancellationToken>>(_ => new AlwaysFailingValidator<CancellationToken>());
            collection.AddScoped<IValidator<Stream>>(_ => new AlwaysFailingValidator<Stream>());
            collection.AddScoped<IValidator<System.IO.Pipelines.PipeReader>>(
                _ => new AlwaysFailingValidator<System.IO.Pipelines.PipeReader>()
            );
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        endpoints
            .MapGroup("/api")
            .ValidateArguments()
            .MapPost(
                "/special",
                (
                    HttpContext ctx,
                    System.Security.Claims.ClaimsPrincipal user,
                    CancellationToken ct,
                    Stream body,
                    System.IO.Pipelines.PipeReader reader
                ) => TypedResults.Ok("ok")
            );
        var httpContext = MinimalApiTestHost.CreatePostContext(services, "");

        // when
        await MinimalApiTestHost.SingleEndpoint(endpoints).RequestDelegate!(httpContext);

        // then
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public void should_reject_a_null_builder()
    {
        // when
        var validate = () => ((RouteGroupBuilder)null!).ValidateArguments();
        var validateOne = () => ((RouteHandlerBuilder)null!).Validate<ValidatorFilterTestRequest>();

        // then
        validate.Should().Throw<ArgumentNullException>();
        validateOne.Should().Throw<ArgumentNullException>();
    }

    private static List<int> _StatusCodes(Endpoint endpoint)
    {
        return [.. endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(response => response.StatusCode)];
    }

    private static ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(services =>
            services.AddScoped<IValidator<ValidatorFilterTestRequest>, ValidatorFilterTestRequestValidator>()
        );
    }

    private sealed class CountingValidator : AbstractValidator<ValidatorFilterTestRequest>
    {
        public CountingValidator()
        {
            RuleFor(x => x.Name).Must(_ => ++Calls > 0);
        }

        public int Calls { get; private set; }
    }

    public sealed record PageQuery(int Size);

    public sealed class PageQueryValidator : AbstractValidator<PageQuery>
    {
        public PageQueryValidator()
        {
            RuleFor(x => x.Size).LessThanOrEqualTo(50);
        }
    }

    public sealed record InjectedServiceOptions(string Value);

    public sealed class InjectedServiceOptionsValidator : AbstractValidator<InjectedServiceOptions>
    {
        public InjectedServiceOptionsValidator()
        {
            RuleFor(x => x.Value).NotEmpty();
        }
    }

    private sealed class AlwaysFailingValidator<T> : AbstractValidator<T>
    {
        public AlwaysFailingValidator()
        {
            RuleFor(x => x).Must(_ => false).WithMessage("Should not run");
        }
    }

    public readonly record struct StructFilterRequest(string Name);

    public sealed class StructFilterRequestValidator : AbstractValidator<StructFilterRequest>
    {
        public StructFilterRequestValidator()
        {
            RuleFor(x => x.Name).NotEmpty();
        }
    }

    public readonly record struct StructMediatorRequest(string Name) : IRequest<string>;

    private sealed class CountingStructMediatorValidator : AbstractValidator<StructMediatorRequest>
    {
        public CountingStructMediatorValidator()
        {
            RuleFor(x => x.Name).NotEmpty();
            RuleFor(x => x.Name).Must(_ => ++Calls > 0);
        }

        public int Calls { get; private set; }
    }
}
