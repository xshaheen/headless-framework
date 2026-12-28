// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.ConfigurationSchema;
using Headless.MultiTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

[assembly: ConfigurationSchema(SetupHeadlessTenancyTelemetry.SectionPath, typeof(TenantTelemetryOptions))]

namespace Headless.MultiTenancy;

/// <summary>Configures tenant telemetry enrichment through the root Headless tenancy builder.</summary>
public static class SetupHeadlessTenancyTelemetry
{
    /// <summary>The canonical configuration section path for <see cref="TenantTelemetryOptions"/> (<c>Headless:MultiTenancy:Telemetry</c>).</summary>
    public const string SectionPath = "Headless:MultiTenancy:Telemetry";

    /// <summary>
    /// Binds <see cref="TenantTelemetryOptions"/> from the canonical <see cref="SectionPath"/>
    /// (<c>Headless:MultiTenancy:Telemetry</c>) configuration section.
    /// </summary>
    /// <param name="builder">The root tenancy builder.</param>
    /// <returns>The same root tenancy builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static HeadlessTenancyBuilder Telemetry(this HeadlessTenancyBuilder builder)
    {
        Argument.IsNotNull(builder);

        _EnsureValidated(builder.Services);
        builder.Services.AddOptions<TenantTelemetryOptions>().BindSection(SectionPath);

        return builder;
    }

    /// <summary>Binds <see cref="TenantTelemetryOptions"/> from <paramref name="configuration"/>.</summary>
    /// <param name="builder">The root tenancy builder.</param>
    /// <param name="configuration">The configuration section to bind from.</param>
    /// <returns>The same root tenancy builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configuration"/> is <see langword="null"/>.</exception>
    public static HeadlessTenancyBuilder Telemetry(this HeadlessTenancyBuilder builder, IConfiguration configuration)
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(configuration);

        _EnsureValidated(builder.Services);
        builder.Services.BindOptions<TenantTelemetryOptions>(configuration);

        return builder;
    }

    /// <summary>
    /// Configures <see cref="TenantTelemetryOptions"/>: the log and span attribute names, and which channels are
    /// enriched. Enrichment is on with the defaults when this is never called.
    /// </summary>
    /// <param name="builder">The root tenancy builder.</param>
    /// <param name="configure">The options callback.</param>
    /// <returns>The same root tenancy builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    public static HeadlessTenancyBuilder Telemetry(
        this HeadlessTenancyBuilder builder,
        Action<TenantTelemetryOptions> configure
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(configure);

        _EnsureValidated(builder.Services);
        builder.Services.Configure(configure);

        return builder;
    }

    /// <summary>
    /// Configures <see cref="TenantTelemetryOptions"/> with access to the resolved <see cref="IServiceProvider"/>.
    /// </summary>
    /// <param name="builder">The root tenancy builder.</param>
    /// <param name="configure">The options callback with service resolution.</param>
    /// <returns>The same root tenancy builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    public static HeadlessTenancyBuilder Telemetry(
        this HeadlessTenancyBuilder builder,
        Action<TenantTelemetryOptions, IServiceProvider> configure
    )
    {
        Argument.IsNotNull(builder);
        Argument.IsNotNull(configure);

        _EnsureValidated(builder.Services);
        builder.Services.Configure(configure);

        return builder;
    }

    private static void _EnsureValidated(IServiceCollection services)
    {
        if (!services.Any(static s => s.ServiceType == typeof(TenantTelemetryOptionsValidationRegistration)))
        {
            services.AddSingleton<TenantTelemetryOptionsValidationRegistration>();
            services.AddOptions<TenantTelemetryOptions, TenantTelemetryOptionsValidator>();
        }
    }

    private sealed class TenantTelemetryOptionsValidationRegistration;
}
