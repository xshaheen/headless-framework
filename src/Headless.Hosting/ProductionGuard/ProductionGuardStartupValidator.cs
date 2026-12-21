// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>
/// Fails a <c>Production</c> host when a production guard rule is triggered and the application did not acknowledge it.
/// </summary>
/// <remarks>
/// A container without an <see cref="IHostEnvironment" />, such as a test that builds its own services, is never
/// guarded: without a host there is no environment to call production.
/// </remarks>
internal sealed class ProductionGuardStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    /// <inheritdoc />
    /// <exception cref="ProductionGuardException">One or more triggered rules are not acknowledged.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        ThrowIfViolated(services);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the guard outside the validator too, for a startup step that registers ahead of the validators and would
    /// otherwise write before they run.
    /// </summary>
    /// <exception cref="ProductionGuardException">One or more triggered rules are not acknowledged.</exception>
    public static void ThrowIfViolated(IServiceProvider services)
    {
        if (
            services.GetService<IHostEnvironment>()?.IsProduction() != true
            || services.GetService<ProductionGuardRegistry>() is not { } registry
        )
        {
            return;
        }

        var allowed = services.GetService<IOptions<ProductionGuardOptions>>()?.Value.AllowedRules ?? [];

        var violations = registry
            .Rules.Where(rule =>
                !allowed.Contains(rule.Id, StringComparer.Ordinal)
                && (rule.IsTriggered is null || rule.IsTriggered(registry.Services))
            )
            .ToArray();

        if (violations.Length == 0)
        {
            return;
        }

        var lines = violations.Select(rule =>
            $"  - {rule.Id}: {rule.Reason} To accept it, call services.ConfigureProductionGuard(options => options.AllowInProduction(\"{rule.Id}\"))."
        );

        var message =
            $"Headless production guard failed: {violations.Length} development-only setting(s) are active in the Production environment."
            + Environment.NewLine
            + string.Join(Environment.NewLine, lines);

        throw new ProductionGuardException(message, [.. violations.Select(rule => rule.Id)]);
    }
}
