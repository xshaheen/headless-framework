// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Middlewares;

public sealed class RequestCultureExceptionHandlersTests : TestBase
{
    private static readonly CultureInfo _Arabic = CultureInfo.GetCultureInfo("ar");
    private static readonly CultureInfo _English = CultureInfo.GetCultureInfo("en");

    [Fact]
    public async Task should_run_every_registered_handler_in_the_request_culture_in_registration_order()
    {
        // given - one handler of each registration shape, on both sides of AddHeadlessProblemDetails, plus a keyed
        // registration the exception handler middleware never resolves
        var seen = new List<string>();
        var services = _CreateServices();
        services.AddSingleton<IExceptionHandler>(new RecordingHandler("instance", seen));
        services.AddHeadlessProblemDetails();
        services.AddSingleton<IExceptionHandler>(_ => new RecordingHandler("factory", seen));
        services.AddExceptionHandler<TypeRegisteredHandler>();
        services.AddSingleton(seen);
        services.AddKeyedSingleton<IExceptionHandler>("keyed", new RecordingHandler("keyed", seen));
        await using var provider = services.BuildServiceProvider();
        var httpContext = _CreateArabicRequest(provider);
        using var serverCulture = CultureHelper.Use(_English);

        // when
        var handlers = provider.GetRequiredService<IEnumerable<IExceptionHandler>>().ToList();

        foreach (var handler in handlers)
        {
            await handler.TryHandleAsync(httpContext, new InvalidOperationException("unmapped"), AbortToken);
        }

        // then - the framework's own handler sits second and maps nothing here, so it records nothing
        handlers.Should().HaveCount(4).And.AllBeOfType<RequestCultureExceptionHandler>();
        seen.Should().Equal("instance:ar", "factory:ar", "type:ar");
        CultureInfo.CurrentUICulture.Should().Be(_English);
    }

    [Fact]
    public async Task should_restore_the_culture_when_a_handler_throws()
    {
        // given
        var services = _CreateServices();
        services.AddHeadlessProblemDetails();
        services.AddSingleton<IExceptionHandler>(new ThrowingHandler());
        await using var provider = services.BuildServiceProvider();
        var throwing = provider.GetRequiredService<IEnumerable<IExceptionHandler>>().Last();
        var httpContext = _CreateArabicRequest(provider);
        using var serverCulture = CultureHelper.Use(_English);

        // when
        var act = async () =>
            await throwing.TryHandleAsync(httpContext, new InvalidOperationException("unmapped"), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("ar");
        CultureInfo.CurrentUICulture.Should().Be(_English);
    }

    [Fact]
    public async Task should_dispose_the_handlers_it_created_but_not_an_instance_the_app_supplied()
    {
        // given
        using var supplied = new DisposableHandler();
        var services = _CreateServices();
        services.AddHeadlessProblemDetails();
        services.AddSingleton<IExceptionHandler>(supplied);
        services.AddExceptionHandler<DisposableHandler>();
        var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<IEnumerable<IExceptionHandler>>();
        var created = DisposableHandler.LastCreated!;

        // when
        await provider.DisposeAsync();

        // then
        created.Should().NotBeSameAs(supplied);
        created.Disposed.Should().BeTrue();
        supplied.Disposed.Should().BeFalse();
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

    private static DefaultHttpContext _CreateArabicRequest(IServiceProvider provider)
    {
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        httpContext.Features.Set<IRequestCultureFeature>(
            new RequestCultureFeature(new RequestCulture(_Arabic), provider: null)
        );

        return httpContext;
    }

    private sealed class RecordingHandler(string name, List<string> seen) : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            seen.Add($"{name}:{CultureInfo.CurrentUICulture.Name}");
            return ValueTask.FromResult(false);
        }
    }

    private sealed class TypeRegisteredHandler(List<string> seen) : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            seen.Add($"type:{CultureInfo.CurrentUICulture.Name}");
            return ValueTask.FromResult(false);
        }
    }

    private sealed class ThrowingHandler : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            throw new InvalidOperationException(CultureInfo.CurrentUICulture.Name);
        }
    }

    private sealed class DisposableHandler : IExceptionHandler, IDisposable
    {
        public DisposableHandler()
        {
            LastCreated = this;
        }

        public static DisposableHandler? LastCreated { get; private set; }

        public bool Disposed { get; private set; }

        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(false);
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }
}
