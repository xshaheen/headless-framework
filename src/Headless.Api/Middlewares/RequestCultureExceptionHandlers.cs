// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

/// <summary>
/// Makes <see cref="IEnumerable{T}"/> of <see cref="IExceptionHandler"/> resolve to every registered handler, in
/// registration order, each behind <see cref="RequestCultureExceptionHandler"/>.
/// </summary>
/// <remarks>
/// <para>
/// Handlers are peers in one enumeration, and an app registers its own before or after <c>AddHeadless</c>, so no
/// single handler can apply the culture for the others: a culture one handler sets does not flow to the next. The
/// container resolves an explicit <see cref="IEnumerable{T}"/> registration ahead of the collection it would build,
/// and this registration reads the service collection when the list is first resolved, so a handler registered
/// after this call is wrapped too.
/// </para>
/// <para>
/// ASP.NET Core resolves the list once from the root provider, so each handler gets one instance whatever lifetime
/// it was registered with. The list owns the instances it created and disposes them with the container.
/// </para>
/// </remarks>
internal sealed class RequestCultureExceptionHandlers : IEnumerable<IExceptionHandler>, IAsyncDisposable, IDisposable
{
    private readonly IExceptionHandler[] _handlers;
    private readonly object[] _owned;

    private RequestCultureExceptionHandlers(IExceptionHandler[] handlers, object[] owned)
    {
        _handlers = handlers;
        _owned = owned;
    }

    public static void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IEnumerable<IExceptionHandler>>(provider => _Create(provider, services));
    }

    private static RequestCultureExceptionHandlers _Create(IServiceProvider provider, IServiceCollection services)
    {
        var handlers = new List<IExceptionHandler>();
        var owned = new List<object>();

        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService || descriptor.ServiceType != typeof(IExceptionHandler))
            {
                continue;
            }

            IExceptionHandler handler;

            if (descriptor.ImplementationInstance is IExceptionHandler instance)
            {
                // The container never disposes an instance the app handed it, so neither does the list.
                handler = instance;
            }
            else
            {
                handler = descriptor.ImplementationFactory is { } factory
                    ? (IExceptionHandler)factory(provider)
                    : (IExceptionHandler)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!);

                owned.Add(handler);
            }

            handlers.Add(new RequestCultureExceptionHandler(handler));
        }

        return new RequestCultureExceptionHandlers([.. handlers], [.. owned]);
    }

    public IEnumerator<IExceptionHandler> GetEnumerator() =>
        ((IEnumerable<IExceptionHandler>)_handlers).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public async ValueTask DisposeAsync()
    {
        foreach (var handler in _owned)
        {
            switch (handler)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    public void Dispose()
    {
        foreach (var handler in _owned)
        {
            (handler as IDisposable)?.Dispose();
        }
    }
}
