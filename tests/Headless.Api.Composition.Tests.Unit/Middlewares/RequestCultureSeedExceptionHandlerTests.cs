// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Middlewares;

public sealed class RequestCultureSeedExceptionHandlerTests : TestBase
{
    private static readonly CultureInfo _Arabic = CultureInfo.GetCultureInfo("ar");
    private static readonly CultureInfo _English = CultureInfo.GetCultureInfo("en");

    [Fact]
    public async Task should_run_first_ahead_of_handlers_registered_before_and_after_problem_details()
    {
        // given
        var before = new NoOpHandler();
        var after = new NoOpHandler();
        var services = _CreateServices();
        services.AddSingleton<IExceptionHandler>(before);
        services.AddHeadlessProblemDetails();
        services.AddSingleton<IExceptionHandler>(after);
        await using var provider = services.BuildServiceProvider();

        // when
        var handlers = provider.GetRequiredService<IEnumerable<IExceptionHandler>>().ToList();

        // then
        handlers.Should().HaveCount(4);
        handlers[0].Should().BeOfType<RequestCultureSeedExceptionHandler>();
        handlers[1].Should().BeSameAs(before);
        handlers[2].Should().BeOfType<HeadlessApiExceptionHandler>();
        handlers[3].Should().BeSameAs(after);
    }

    [Fact]
    public void should_register_once_when_problem_details_is_added_twice()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessProblemDetails();
        services.AddSingleton<IExceptionHandler>(new NoOpHandler());

        // when
        services.AddHeadlessProblemDetails();

        // then
        var handlerTypes = services
            .Where(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IExceptionHandler))
            .Select(descriptor => descriptor.ImplementationType)
            .ToList();
        handlerTypes.Should().ContainSingle(type => type == typeof(RequestCultureSeedExceptionHandler));
        handlerTypes[0].Should().Be<RequestCultureSeedExceptionHandler>();
    }

    [Fact]
    public async Task should_apply_the_request_culture_and_leave_the_exception_unhandled()
    {
        // given
        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(_Arabic, _Arabic), provider: null)
        );
        using var serverCulture = CultureHelper.Use(_English);

        // when
        var handled = await new RequestCultureSeedExceptionHandler().TryHandleAsync(
            httpContext,
            new InvalidOperationException("unmapped"),
            AbortToken
        );

        // then - the handler completes synchronously, so its culture is still on this flow
        handled.Should().BeFalse();
        CultureInfo.CurrentCulture.Should().Be(_Arabic);
        CultureInfo.CurrentUICulture.Should().Be(_Arabic);
    }

    [Fact]
    public async Task should_keep_the_current_culture_when_request_localization_did_not_run()
    {
        // given
        using var serverCulture = CultureHelper.Use(_English);

        // when
        var handled = await new RequestCultureSeedExceptionHandler().TryHandleAsync(
            new DefaultHttpContext(),
            new InvalidOperationException("unmapped"),
            AbortToken
        );

        // then
        handled.Should().BeFalse();
        CultureInfo.CurrentCulture.Should().Be(_English);
        CultureInfo.CurrentUICulture.Should().Be(_English);
    }

    private static ServiceCollection _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton(Substitute.For<Headless.Context.IBuildInformationAccessor>());
        services.AddSingleton(TimeProvider.System);

        return services;
    }

    private sealed class NoOpHandler : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(false);
        }
    }
}
