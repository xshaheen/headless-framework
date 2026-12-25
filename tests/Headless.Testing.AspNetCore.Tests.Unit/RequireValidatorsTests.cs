// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using FluentValidation;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class RequireValidatorsTests : TestBase
{
    private static readonly Assembly _Messages = typeof(RequireValidatorsTests).Assembly;

    [Fact]
    public async Task should_name_each_message_without_a_validator_on_its_own_line()
    {
        await using var app = await _StartAsync();

        _Failure(app, static options => options.RequireValidators(_Messages))
            .Should()
            .Contain("4 message(s) without a validator")
            .And.EndWith(
                string.Join(
                    Environment.NewLine + "  ",
                    "",
                    typeof(ArchiveOrder),
                    typeof(CreateOrder),
                    typeof(FindOrder),
                    typeof(RenameOrder)
                )
            );
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    public async Task should_count_a_registered_validator(ServiceLifetime lifetime)
    {
        await using var app = await _StartAsync(services =>
            services.Add(new(typeof(IValidator<CreateOrder>), typeof(CreateOrderValidator), lifetime))
        );

        _Failure(app, static options => options.RequireValidators(_Messages))
            .Should()
            .Contain("3 message(s)")
            .And.NotContain(typeof(CreateOrder).ToString());
    }

    [Fact]
    public async Task should_pass_once_every_message_is_validated_or_allowed()
    {
        await using var app = await _StartAsync(static services =>
            services.AddScoped<IValidator<CreateOrder>, CreateOrderValidator>()
        );

        var act = () =>
            EndpointAssertions.ShouldBeValid(app.Services, static options =>
                options
                    .RequireValidators(_Messages)
                    .AllowWithoutValidator(typeof(ArchiveOrder), typeof(FindOrder), typeof(RenameOrder))
            );

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_report_an_allowed_type_that_needs_no_entry()
    {
        await using var app = await _StartAsync(static services =>
            services.AddScoped<IValidator<CreateOrder>, CreateOrderValidator>()
        );

        _Failure(app, static options =>
                options
                    .RequireValidators(_Messages)
                    .AllowWithoutValidator(typeof(ArchiveOrder), typeof(FindOrder), typeof(RenameOrder))
                    .AllowWithoutValidator(typeof(CreateOrder), typeof(GetServerTime), typeof(string))
            )
            .Should()
            .Contain("3 type(s) passed to AllowWithoutValidator that need no entry")
            .And.Contain($"  {typeof(CreateOrder)}")
            .And.Contain($"  {typeof(GetServerTime)}")
            .And.Contain("  System.String")
            .And.NotContain("without a validator.");
    }

    [Fact]
    public async Task should_report_an_allowed_type_outside_the_named_assemblies()
    {
        await using var app = await _StartAsync();

        _Failure(app, static options => options.AllowWithoutValidator(typeof(CreateOrder)))
            .Should()
            .Contain("1 type(s) passed to AllowWithoutValidator")
            .And.Contain(typeof(CreateOrder).ToString());
    }

    [Fact]
    public async Task should_not_look_for_validators_unless_asked()
    {
        await using var app = await _StartAsync();

        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_reject_null_arguments()
    {
        await using var app = await _StartAsync();

        var assemblies = () => EndpointAssertions.ShouldBeValid(app.Services, static x => x.RequireValidators(null!));
        var types = () => EndpointAssertions.ShouldBeValid(app.Services, static x => x.AllowWithoutValidator(null!));

        assemblies.Should().Throw<ArgumentNullException>();
        types.Should().Throw<ArgumentNullException>();
    }

    private static string _Failure(WebApplication app, Action<EndpointAssertionOptions> configure)
    {
        var act = () => EndpointAssertions.ShouldBeValid(app.Services, configure);

        return act.Should().Throw<Exception>().Which.Message;
    }

    private static async Task<WebApplication> _StartAsync(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapGet("/", static () => "ok");
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed record CreateOrder(string Name) : IRequest<Guid>;

    private sealed record RenameOrder(string Name) : ICommand<Guid>;

    private sealed record FindOrder(string Name) : IQuery<Guid>;

    // Its only property is inherited.
    private sealed record ArchiveOrder : OrderRequest;

    private abstract record OrderRequest : IRequest
    {
        public Guid Id { get; init; }
    }

    private sealed record GetServerTime : IRequest<DateTimeOffset>
    {
        public static int Version => 1;

        public string? Zone { private get; init; }

        public override string ToString() => Zone ?? "UTC";
    }

    private sealed record Import<T>(T Item) : IRequest<Guid>;

    private sealed record OrderCreated(Guid Id) : INotification;

    private sealed record ListOrders(string Name) : IStreamRequest<Guid>;

    private sealed class CreateOrderValidator : AbstractValidator<CreateOrder>;
}
