// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>Answers which types a host registers for a service, by creating the services once.</summary>
internal sealed class HostServices(IServiceProvider services)
{
    private readonly Dictionary<Type, Registrations?> _registrations = [];
    private readonly IServiceProviderIsService? _isService = services.GetService<IServiceProviderIsService>();

    /// <summary>
    /// Lists the types a caller of <paramref name="service"/> can get, none when the host registers none. Returns
    /// <see langword="null"/> when a registration exists that cannot be created outside a request.
    /// </summary>
    /// <param name="service">The service type.</param>
    /// <param name="all">
    /// Whether some code takes every registration. Without a key the last registration is the one a caller gets; which
    /// key a caller asks for is unknown, so each keyed one counts.
    /// </param>
    public IReadOnlyCollection<Type>? Find(Type service, bool all)
    {
        if (!_registrations.TryGetValue(service, out var found))
        {
            found = _Create(service);
            _registrations.Add(service, found);
        }

        return found is null ? null : [.. all ? found.Unkeyed : found.Unkeyed.TakeLast(1), .. found.Keyed];
    }

    private Registrations? _Create(Type service)
    {
        if (service.IsByRefLike || service.ContainsGenericParameters)
        {
            return new([], []);
        }

        try
        {
            Type[] unkeyed = _isService?.IsService(service) is false ? [] : _TypesOf(services.GetServices(service));
            Type[] keyed =
                services is IKeyedServiceProvider
                    ? _TypesOf(services.GetKeyedServices(service, KeyedService.AnyKey))
                    : [];

            return new(unkeyed, keyed);
        }
#pragma warning disable CA1031, ERP022 // The application's own factories run, so any exception means "unknown", and the walk then counts every type of the assemblies.
        catch (Exception)
        {
            return null;
        }
#pragma warning restore CA1031, ERP022
    }

    private static Type[] _TypesOf(IEnumerable<object?> instances) =>
        [.. instances.OfType<object>().Select(static x => x.GetType())];

    private sealed record Registrations(Type[] Unkeyed, Type[] Keyed);
}
