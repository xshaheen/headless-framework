// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>The options whose startup validation runs <see cref="UnknownConfigurationKeyValidator"/>. Holds no setting.</summary>
internal sealed class UnknownConfigurationKeyOptions;

/// <summary>
/// Fails the host's start when a Headless configuration section holds a key that no option reads, or when a section under
/// <c>Headless:</c> belongs to no Headless package, because the configuration binder ignores both silently.
/// </summary>
/// <remarks>
/// It runs with the options validation, so a misspelled required key is reported beside the error for the missing
/// value. It is one pass over the configuration in memory. A key's value never appears in a message, because an unknown
/// key can hold a secret.
/// </remarks>
internal sealed class UnknownConfigurationKeyValidator(IServiceProvider serviceProvider)
    : IValidateOptions<UnknownConfigurationKeyOptions>
{
    public ValidateOptionsResult Validate(string? name, UnknownConfigurationKeyOptions options)
    {
        // Without a configuration in the container there is no root to read, and options come from code.
        if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
        {
            return ValidateOptionsResult.Success;
        }

        var boundSections = serviceProvider.GetServices<BoundConfigurationSection>().ToList();
        var problems = new UnknownConfigurationKeyScan(configuration, boundSections).Run();

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}

internal static class UnknownConfigurationKeyExtensions
{
    /// <summary>
    /// Adds <see cref="UnknownConfigurationKeyValidator"/> to the host's startup validation. Every helper that registers
    /// or binds options calls it, so a host gets the check with its first Headless package. Repeated calls add nothing.
    /// </summary>
    internal static IServiceCollection AddUnknownConfigurationKeyCheck(this IServiceCollection services)
    {
        if (
            services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IValidateOptions<UnknownConfigurationKeyOptions>)
            )
        )
        {
            return services;
        }

        services.AddSingleton<IValidateOptions<UnknownConfigurationKeyOptions>, UnknownConfigurationKeyValidator>();
        services.AddOptions<UnknownConfigurationKeyOptions>().ValidateOnStart();

        return services;
    }
}
