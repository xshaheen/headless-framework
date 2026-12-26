// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentValidation;
using Headless.Api;
using Headless.Context;
using Headless.Mediator;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Validation;

/// <summary>
/// Pins that, with AddHeadlessMvcArgumentValidation(), an MVC action argument with a registered FluentValidation
/// validator is validated before the action runs, answering one 422 with every failure, as a Minimal API endpoint under
/// ValidateArguments() does.
/// </summary>
public sealed class ArgumentValidationActionFilterTests : TestBase
{
    [Fact]
    public async Task should_answer_422_with_every_failure_when_an_argument_is_invalid()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders", new { name = "", quantity = 0 }, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var errors = body.RootElement.GetProperty("errors").EnumerateObject().Select(x => x.Name.ToUpperInvariant());
        errors.Should().BeEquivalentTo(["NAME", "QUANTITY"]);
    }

    [Fact]
    public async Task should_run_the_action_when_the_argument_is_valid()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders", new { name = "Lamp", quantity = 2 }, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("Lamp x2");
    }

    [Fact]
    public async Task should_run_an_action_whose_arguments_have_no_validator()
    {
        await using var app = await _StartAsync();

        var echoed = await app.GetTestClient().GetStringAsync("/orders/echo?text=hi", AbortToken);

        echoed.Should().Be("hi");
    }

    [Fact]
    public async Task should_answer_the_binding_failure_before_any_validator_runs()
    {
        await using var app = await _StartAsync();

        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders", new { name = "Lamp", quantity = "many" }, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_not_validate_a_request_whose_binding_failed_on_a_plain_controller()
    {
        await using var app = await _StartAsync();

        // Without [ApiController] the binding failure reaches the action; validating the defaults it left would answer
        // a 422 about values the client never sent.
        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/plain-orders", new { name = "", quantity = "many" }, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("model state invalid");
    }

    [Fact]
    public async Task should_run_the_action_with_an_invalid_argument_when_validation_is_not_added()
    {
        // An app that validates in its mediator leaves the profile off, so its validators run once.
        await using var app = await _StartAsync(validateArguments: false);

        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders", new { name = "", quantity = 0 }, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(" x0");
        _Filters(app).Should().BeEmpty();
    }

    [Fact]
    public async Task should_add_one_filter_when_validation_is_added_twice()
    {
        await using var app = await _StartAsync(configure: services => services.AddHeadlessMvcArgumentValidation());

        _Filters(app).Should().ContainSingle();
    }

    [Fact]
    public async Task should_give_each_host_its_own_filter()
    {
        await using var first = await _StartAsync();
        await using var second = await _StartAsync();

        _Filters(first).Single().Should().NotBeSameAs(_Filters(second).Single());
    }

    [Fact]
    public async Task should_name_the_request_when_the_host_has_no_handler_at_all()
    {
        // given a host that forgot the module of its handlers
        var services = new ServiceCollection();
        services.ConfigureHeadlessMvc();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        // when
        var send = async () => await sender.Send(new RenameOrder("Lamp"), AbortToken);

        // then
        await send.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage($"*'{typeof(RenameOrder)}'*AddModule<AppModule>()*");
    }

    [Fact]
    public async Task should_run_a_validator_once_when_the_module_and_the_host_register_it()
    {
        // given - the module registers a validator for its contract and as itself
        var validator = new RenameOrderValidator();
        await using var app = await _StartAsync(configure: services =>
        {
            services.AddRequestHandler<RenameOrder, string, RenameOrderHandler>();
            services.AddSingleton(validator);
            services.AddSingleton<IValidator<RenameOrder>>(validator);
            services.AddSingleton<IValidator<RenameOrder>>(validator);
        });

        // when
        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders/rename", new RenameOrder(""), AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        validator.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("", HttpStatusCode.UnprocessableEntity)]
    [InlineData("Lamp", HttpStatusCode.OK)]
    public async Task should_run_the_validators_of_a_mediator_request_once(string name, HttpStatusCode expected)
    {
        // given an action that takes a mediator request and sends it, under argument validation
        var validator = new RenameOrderValidator();
        await using var app = await _StartAsync(configure: services =>
        {
            services.AddRequestHandler<RenameOrder, string, RenameOrderHandler>();
            services.AddSingleton<IValidator<RenameOrder>>(validator);
        });

        // when
        using var response = await app.GetTestClient()
            .PostAsJsonAsync("/orders/rename", new RenameOrder(name), AbortToken);

        // then
        response.StatusCode.Should().Be(expected);
        validator.Calls.Should().Be(1);
    }

    private static List<object> _Filters(WebApplication app)
    {
        return
        [
            .. app
                .Services.GetRequiredService<IOptions<MvcOptions>>()
                .Value.Filters.Where(x =>
                    string.Equals(x.GetType().Name, "ArgumentValidationActionFilter", StringComparison.Ordinal)
                ),
        ];
    }

    private static async Task<WebApplication> _StartAsync(
        bool validateArguments = true,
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
        builder.Services.AddSingleton<IValidator<CreateOrder>, CreateOrderValidator>();
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.FeatureProviders.Add(new OrdersControllerFeature());
            });
        builder.Services.ConfigureHeadlessMvc();

        if (validateArguments)
        {
            builder.Services.AddHeadlessMvcArgumentValidation();
        }

        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapControllers();
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed class OrdersControllerFeature : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Add(typeof(OrdersController).GetTypeInfo());
            feature.Controllers.Add(typeof(PlainOrdersController).GetTypeInfo());
        }
    }
}

public sealed record CreateOrder(string Name, int Quantity);

public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
{
    public CreateOrderValidator()
    {
        RuleFor(x => x.Name).NotEmpty();
        RuleFor(x => x.Quantity).GreaterThan(0);
    }
}

[NonController]
[ApiController]
[Route("orders")]
public sealed class OrdersController : ControllerBase
{
    [HttpPost]
    public string Create(CreateOrder order) => $"{order.Name} x{order.Quantity}";

    [HttpGet("echo")]
    public string Echo([FromQuery] string text) => text;

    [HttpPost("rename")]
    public async Task<string> Rename(
        RenameOrder request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken
    ) => await sender.Send(request, cancellationToken);
}

public sealed record RenameOrder(string Name) : IRequest<string>;

public sealed class RenameOrderHandler : IRequestHandler<RenameOrder, string>
{
    public ValueTask<string> Handle(RenameOrder request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(request.Name);
}

public sealed class RenameOrderValidator : AbstractValidator<RenameOrder>
{
    public RenameOrderValidator()
    {
        RuleFor(x => x.Name).NotEmpty();
        RuleFor(x => x.Name).Must(_ => ++Calls > 0);
    }

    public int Calls { get; private set; }
}

#pragma warning disable AV0014 // The fix would defeat the test: this controller has no [ApiController] on purpose.
[NonController]
[Route("plain-orders")]
public sealed class PlainOrdersController : ControllerBase
{
    [HttpPost]
    public string Create([FromBody] CreateOrder order) => ModelState.IsValid ? order.Name : "model state invalid";
}
#pragma warning restore AV0014
