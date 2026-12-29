// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Hosting.Testing;

/// <summary>
/// Validates a host's composition without starting it, so a unit test finds a missing provider or a wrong option
/// without Docker.
/// </summary>
/// <remarks>
/// <para>
/// It runs what the <c>describe</c> verb validates: the options marked <c>ValidateOnStart</c>, then every
/// <see cref="IHeadlessStartupValidator" /> except the live resource check. A single failing validator's exception is
/// rethrown unwrapped, and two or more throw <see cref="StartupValidationException" />. No hosted service starts and
/// no resource is probed. A validator's own code still runs, so one that reaches a dependency reaches it here.
/// </para>
/// <para>
/// To check a graph that is only partly registered, name the roots the host needs in <c>scopedServiceTypes</c> or
/// resolve them in <c>validateScope</c>. Both run after the startup validation, in one scope that is disposed whether
/// they pass or fail. The provider must have been built without <c>ValidateOnBuild</c>, which rejects every
/// unresolvable registration, including ones no root needs.
/// </para>
/// </remarks>
public static class HostCompositionValidator
{
    /// <summary>Validates the composition behind <paramref name="services" />.</summary>
    /// <param name="services">The root service provider. The caller keeps ownership of it.</param>
    /// <param name="scopedServiceTypes">The services to resolve in a temporary scope.</param>
    /// <param name="validateScope">A callback that resolves what it needs from that scope, run after the types.</param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    /// <returns>A task that completes when every check has passed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scopedServiceTypes" /> contains a <see langword="null" /> element.
    /// </exception>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// An option validated on start is invalid.
    /// </exception>
    /// <exception cref="StartupValidationException">Two or more startup validators failed.</exception>
    /// <exception cref="InvalidOperationException">A selected service or one of its dependencies is missing.</exception>
    public static async Task ValidateAsync(
        IServiceProvider services,
        IReadOnlyCollection<Type>? scopedServiceTypes = null,
        Func<IServiceProvider, CancellationToken, Task>? validateScope = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(services);

        if (scopedServiceTypes is not null)
        {
            Argument.HasNoNulls(scopedServiceTypes);
        }

        await StartupValidationSequence
            .ValidateAsync(services, includeResourceChecks: false, cancellationToken)
            .ConfigureAwait(false);

        if (scopedServiceTypes is not { Count: > 0 } && validateScope is null)
        {
            return;
        }

        var scope = services.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            foreach (var serviceType in scopedServiceTypes ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = scope.ServiceProvider.GetRequiredService(serviceType);
            }

            if (validateScope is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await validateScope(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Validates the composition of a built host without starting it.</summary>
    /// <remarks>
    /// Pass a configured <c>WebApplication</c> after its pipeline calls, so the checks that require them see them.
    /// </remarks>
    /// <param name="host">The built host. The caller keeps ownership of it.</param>
    /// <param name="scopedServiceTypes">The services to resolve in a temporary scope.</param>
    /// <param name="validateScope">A callback that resolves what it needs from that scope, run after the types.</param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    /// <returns>A task that completes when every check has passed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="host" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scopedServiceTypes" /> contains a <see langword="null" /> element.
    /// </exception>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// An option validated on start is invalid.
    /// </exception>
    /// <exception cref="StartupValidationException">Two or more startup validators failed.</exception>
    /// <exception cref="InvalidOperationException">A selected service or one of its dependencies is missing.</exception>
    public static Task ValidateAsync(
        IHost host,
        IReadOnlyCollection<Type>? scopedServiceTypes = null,
        Func<IServiceProvider, CancellationToken, Task>? validateScope = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(host);

        return ValidateAsync(host.Services, scopedServiceTypes, validateScope, cancellationToken);
    }

    /// <summary>Builds the host, validates its composition, and disposes it, without starting it.</summary>
    /// <remarks>
    /// The host is built with the builder's own service provider settings. A builder that turns on
    /// <c>ValidateOnBuild</c>, as the default builder does in <c>Development</c>, rejects a partly registered graph while
    /// it builds: turn it off with <c>UseDefaultServiceProvider</c> first. A <c>HostApplicationBuilder</c> or
    /// <c>WebApplicationBuilder</c> is not an <see cref="IHostBuilder" />: build the host and pass it to the
    /// <see cref="IHost" /> overload.
    /// </remarks>
    /// <param name="builder">The host builder. It can build only once.</param>
    /// <param name="scopedServiceTypes">The services to resolve in a temporary scope.</param>
    /// <param name="validateScope">A callback that resolves what it needs from that scope, run after the types.</param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    /// <returns>A task that completes when every check has passed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scopedServiceTypes" /> contains a <see langword="null" /> element.
    /// </exception>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// An option validated on start is invalid.
    /// </exception>
    /// <exception cref="StartupValidationException">Two or more startup validators failed.</exception>
    /// <exception cref="InvalidOperationException">A selected service or one of its dependencies is missing.</exception>
    public static async Task ValidateAsync(
        IHostBuilder builder,
        IReadOnlyCollection<Type>? scopedServiceTypes = null,
        Func<IServiceProvider, CancellationToken, Task>? validateScope = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(builder);

        if (scopedServiceTypes is not null)
        {
            Argument.HasNoNulls(scopedServiceTypes);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var host = builder.Build();

        try
        {
            await ValidateAsync(host.Services, scopedServiceTypes, validateScope, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (host is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                host.Dispose();
            }
        }
    }
}
