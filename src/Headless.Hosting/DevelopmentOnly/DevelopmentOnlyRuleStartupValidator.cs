// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>
/// Fails a host outside <c>Development</c> and <c>Test</c> when a development-only rule is triggered and the application
/// did not allow it.
/// </summary>
/// <remarks>
/// A container without an <see cref="IHostEnvironment" />, such as a test that builds its own services, is never
/// guarded: without a host there is no environment to judge.
/// </remarks>
internal sealed class DevelopmentOnlyRuleStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    /// <inheritdoc />
    /// <exception cref="DevelopmentOnlyRuleException">One or more triggered rules are not allowed.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        ThrowIfViolated(services);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the check outside the validator too, for a startup step that registers ahead of the validators and would
    /// otherwise write before they run.
    /// </summary>
    /// <exception cref="DevelopmentOnlyRuleException">One or more triggered rules are not allowed.</exception>
    public static void ThrowIfViolated(IServiceProvider services)
    {
        if (
            services.GetService<IHostEnvironment>() is not { } environment
            || environment.IsDevelopmentOrTest()
            || services.GetService<DevelopmentOnlyRuleRegistry>() is not { } registry
        )
        {
            return;
        }

        var allowed = services.GetService<IOptions<DevelopmentOnlyRuleOptions>>()?.Value.AllowedRules ?? [];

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
            $"  - {rule.Id}: {rule.Reason} To allow it, call services.ConfigureDevelopmentOnlyRules(options => options.AllowOutsideDevelopment(\"{rule.Id}\"))."
        );

        var message =
            $"Headless development-only check failed: {violations.Length} development-only setting(s) are active in the '{environment.EnvironmentName}' environment. Only Development and Test accept them, and a host with no environment configured runs as Production."
            + Environment.NewLine
            + string.Join(Environment.NewLine, lines);

        throw new DevelopmentOnlyRuleException(message, [.. violations.Select(rule => rule.Id)]);
    }
}
