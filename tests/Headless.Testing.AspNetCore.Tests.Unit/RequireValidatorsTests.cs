// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using FluentValidation;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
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
                    _NameOf<ArchiveOrder>(),
                    _NameOf<CreateOrder>(),
                    _NameOf<FindOrder>(),
                    _NameOf<RenameOrder>()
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
            .And.NotContain(_NameOf<CreateOrder>());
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
            .And.Contain($"  {_NameOf<CreateOrder>()}")
            .And.Contain($"  {_NameOf<GetServerTime>()}")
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
            .And.Contain(_NameOf<CreateOrder>());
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

    [Fact]
    public async Task should_reject_a_null_element()
    {
        await using var app = await _StartAsync();

        var assemblies = () =>
            EndpointAssertions.ShouldBeValid(app.Services, static x => x.RequireValidators(_Messages, null!));
        var types = () =>
            EndpointAssertions.ShouldBeValid(app.Services, static x =>
                x.AllowWithoutValidator(typeof(CreateOrder), null!)
            );

        assemblies.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("assemblies");
        types.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("messageTypes");
    }

    [Fact]
    public async Task should_not_count_the_validator_of_a_base_type()
    {
        await using var app = await _StartAsync(static services =>
            services.AddScoped<IValidator<OrderRequest>, OrderRequestValidator>()
        );

        _Failure(app, static options => options.RequireValidators(_Messages))
            .Should()
            .Contain("4 message(s)")
            .And.Contain(_NameOf<ArchiveOrder>());
    }

    [Fact]
    public async Task should_skip_unloadable_types_when_scanning_assembly_for_validators()
    {
        var partialAssembly = new PartialLoadAssembly(typeof(CreateOrder), null, typeof(GetServerTime));

        await using var unvalidatedApp = await _StartAsync();
        _Failure(unvalidatedApp, options => options.RequireValidators(partialAssembly))
            .Should()
            .Contain("1 message(s) without a validator")
            .And.Contain(_NameOf<CreateOrder>());

        await using var validatedApp = await _StartAsync(static services =>
            services.AddScoped<IValidator<CreateOrder>, CreateOrderValidator>()
        );
        var act = () =>
            EndpointAssertions.ShouldBeValid(validatedApp.Services, options =>
                options.RequireValidators(partialAssembly)
            );
        act.Should().NotThrow();
    }

    private sealed class PartialLoadAssembly(params Type?[] types) : Assembly
    {
        public override Type[] GetTypes() =>
            throw new ReflectionTypeLoadException(
                types,
                [
                    .. types.Select(static t =>
                        t is null ? new FileNotFoundException("optional dependency missing") : null
                    ),
                ]
            );
    }

    // The failure writes a nested type as C# does.
    private static string _NameOf<T>() => typeof(T).ToString().Replace('+', '.');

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

    internal sealed record CreateOrder(string Name) : IRequest<Result<Guid>>;

    internal sealed record RenameOrder(string Name) : IRequest;

    internal sealed record FindOrder(string Name) : IRequest<Result<Guid>>;

    // Its only property is inherited.
    internal sealed record ArchiveOrder : OrderRequest;

    internal abstract record OrderRequest : IRequest
    {
        public Guid Id { get; init; }
    }

    internal sealed record GetServerTime : IRequest<Result<DateTimeOffset>>
    {
        public static int Version => 1;

        public string? Zone { private get; init; }

        public override string ToString() => Zone ?? "UTC";
    }

    // Generated code cannot name either type, so neither can have a handler.
    private sealed record Hidden(string Name) : IRequest<Result<Guid>>;

    private static class Outer
    {
        internal sealed record HiddenByItsParent(string Name) : IRequest<Result<Guid>>;
    }

    internal sealed class Indexed : IRequest<Result<Guid>>
    {
        public string this[int index] => index.ToString(CultureInfo.InvariantCulture);
    }

    internal readonly ref struct Borrowed : IRequest<Result<Guid>>
    {
        public int Id => 1;
    }

    private sealed record Import<T>(T Item) : IRequest<Result<Guid>>;

    internal sealed record NoRequest(string Name);

    private sealed class CreateOrderValidator : AbstractValidator<CreateOrder>;

    private sealed class OrderRequestValidator : AbstractValidator<OrderRequest>;
}

file sealed record FileLocalOrder(string Name) : IRequest<Result<Guid>>;
