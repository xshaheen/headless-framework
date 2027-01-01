// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentValidation;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Tests.Dispatch;

/// <summary>
/// Drives a mediator request through a real host, handler, and exception handler: the send validates it once, whatever
/// validation the endpoint has.
/// </summary>
public sealed class MediatorRequestValidationTests : TestBase
{
    [Theory]
    [InlineData("none", "", HttpStatusCode.UnprocessableEntity)]
    [InlineData("none", "Lamp", HttpStatusCode.OK)]
    [InlineData("group", "", HttpStatusCode.UnprocessableEntity)]
    [InlineData("group", "Lamp", HttpStatusCode.OK)]
    [InlineData("typed", "", HttpStatusCode.UnprocessableEntity)]
    [InlineData("typed", "Lamp", HttpStatusCode.OK)]
    public async Task should_run_the_validators_of_a_mediator_request_once(
        string endpointValidation,
        string name,
        HttpStatusCode expected
    )
    {
        // given
        var validator = new RenameItemValidator();
        await using var app = await _StartAsync(validator, endpoints =>
        {
            var group = endpoints.MapGroup("");

            if (string.Equals(endpointValidation, "group", StringComparison.Ordinal))
            {
                group.ValidateArguments();
            }

            var endpoint = group.MapPost<RenameItem>("/items");

            if (string.Equals(endpointValidation, "typed", StringComparison.Ordinal))
            {
                endpoint.Validate<RenameItem>();
            }
        });

        // when
        using var response = await app.GetTestClient().PostAsJsonAsync("/items", new RenameItem(name), AbortToken);

        // then
        response.StatusCode.Should().Be(expected);
        validator.Calls.Should().Be(1);

        if (expected is HttpStatusCode.UnprocessableEntity)
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(AbortToken);
            var rule = problem.GetProperty("errors").GetProperty("name")[0];
            rule.GetProperty("code").GetString().Should().Be("g:must_be_not_empty");
            rule.GetProperty("params").GetProperty("propertyName").GetString().Should().Be("Name");
        }
    }

    [Fact]
    public async Task should_create_the_validators_of_a_mediator_request_only_for_the_send()
    {
        // given a validator the container creates each time something asks for it
        var created = 0;
        var validator = new RenameItemValidator();
        await using var app = await _StartAsync(
            validator,
            endpoints => endpoints.MapPost<RenameItem>("/items").Validate<RenameItem>(),
            services =>
                services.Replace(
                    ServiceDescriptor.Transient<IValidator<RenameItem>>(_ =>
                    {
                        Interlocked.Increment(ref created);

                        return validator;
                    })
                )
        );

        // when
        using var response = await app.GetTestClient().PostAsJsonAsync("/items", new RenameItem("Lamp"), AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        created.Should().Be(1);
    }

    [Fact]
    public async Task should_answer_400_when_the_validated_mediator_request_is_missing()
    {
        // given
        var validator = new RenameItemValidator();
        await using var app = await _StartAsync(validator, endpoints =>
            endpoints
                .MapPost("/items", async (RenameItem? request, ISender sender) =>
                    (await sender.Send(request!)).ToHttpResult()
                )
                .Validate<RenameItem>()
        );

        // when the client sends no body
        using var response = await app.GetTestClient().PostAsync("/items", content: null, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        validator.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_name_the_request_when_the_host_has_no_handler_at_all()
    {
        // given a host that forgot the module of its handlers
        var services = new ServiceCollection();
        services.ConfigureHeadlessMinimalApi();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        // when
        var send = async () => await sender.Send(new RenameItem("Lamp"), AbortToken);

        // then
        await send.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage($"*'{typeof(RenameItem)}'*AddModule<TModule>()*");
    }

    [Fact]
    public async Task should_still_validate_an_argument_beside_the_mediator_request()
    {
        // given an endpoint of a validated group that also takes an argument of a plain type
        var validator = new RenameItemValidator();
        await using var app = await _StartAsync(
            validator,
            endpoints =>
                endpoints
                    .MapGroup("")
                    .ValidateArguments()
                    .MapPost("/items", async (RenameItem request, [AsParameters] Paging paging, ISender sender) =>
                        TypedResults.Ok(
                            $"{(await sender.Send(request)).GetValueOrThrow()}, page {paging.Page.ToString(CultureInfo.InvariantCulture)}"
                        )
                    ),
            services => services.AddSingleton<IValidator<Paging>, PagingValidator>()
        );

        // when
        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/items?page=0", new RenameItem("Lamp"), AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        validator.Calls.Should().Be(0);
    }

    private static async Task<WebApplication> _StartAsync(
        RenameItemValidator validator,
        Action<IEndpointRouteBuilder> map,
        Action<IServiceCollection>? configure = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddRequestHandler<RenameItem, Result<string>, RenameItemHandler>();
        builder.Services.AddSingleton<IValidator<RenameItem>>(validator);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    public sealed record RenameItem(string Name) : IRequest<Result<string>>;

    public sealed record Paging(int Page);

    private sealed class RenameItemHandler : IRequestHandler<RenameItem, Result<string>>
    {
        public ValueTask<Result<string>> HandleAsync(RenameItem request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Result<string>>(request.Name);
    }

    private sealed class PagingValidator : AbstractValidator<Paging>
    {
        public PagingValidator()
        {
            RuleFor(x => x.Page).GreaterThan(0);
        }
    }

    private sealed class RenameItemValidator : AbstractValidator<RenameItem>
    {
        public RenameItemValidator()
        {
            RuleFor(x => x.Name).NotEmpty();
            RuleFor(x => x.Name).Must(_ => ++Calls > 0);
        }

        public int Calls { get; private set; }
    }
}
