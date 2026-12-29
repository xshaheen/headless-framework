// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>
/// The startup validation a real start runs, for code that runs it on a host it never starts: the host commands, the
/// composition validator, and the job test harness.
/// </summary>
internal static class StartupValidationSequence
{
    /// <summary>
    /// Runs the <c>ValidateOnStart</c> options validation and then every <see cref="IHeadlessStartupValidator" />.
    /// </summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="includeResourceChecks">
    /// Whether to run <see cref="ResourceStartupValidator" />, which reaches the backing stores.
    /// </param>
    /// <param name="cancellationToken">The token that cancels the validation.</param>
    public static async Task ValidateAsync(
        IServiceProvider services,
        bool includeResourceChecks,
        CancellationToken cancellationToken
    )
    {
        // The same order as a real start: the host validates ValidateOnStart options before any lifecycle service.
        foreach (var validator in services.GetServices<IAsyncStartupValidator>())
        {
            await validator.ValidateAsync(cancellationToken).ConfigureAwait(false);
        }

        var validators = services.GetServices<IHeadlessStartupValidator>();

        if (!includeResourceChecks)
        {
            validators = validators.Where(static v => v is not ResourceStartupValidator);
        }

        await new StartupValidationRunner(validators).StartingAsync(cancellationToken).ConfigureAwait(false);
    }
}
