// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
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
        cancellationToken.ThrowIfCancellationRequested();

        // The same order as a real start: the host validates ValidateOnStart options before any lifecycle service.
        await _ValidateOptionsAsync(services, cancellationToken).ConfigureAwait(false);

        var validators = services.GetServices<IHeadlessStartupValidator>();

        if (!includeResourceChecks)
        {
            validators = validators.Where(static v => v is not ResourceStartupValidator);
        }

        await new StartupValidationRunner(validators).StartingAsync(cancellationToken).ConfigureAwait(false);
    }

    // As a real start does, every options validator runs and their failures are reported together.
    private static async Task _ValidateOptionsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var failures = new List<Exception>();

        foreach (var validator in services.GetServices<IAsyncStartupValidator>())
        {
            try
            {
                await validator.ValidateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (_IsOptionsFailure(exception))
            {
                failures.Add(exception);
            }
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    private static bool _IsOptionsFailure(Exception exception)
    {
        return exception is OptionsValidationException
            || (
                exception is AggregateException aggregate
                && aggregate.InnerExceptions.All(static inner => inner is OptionsValidationException)
            );
    }
}
