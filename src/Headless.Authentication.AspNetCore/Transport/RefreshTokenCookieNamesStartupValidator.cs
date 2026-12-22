// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.AspNetCore;

#pragma warning disable MA0048 // The registration marker exists only for this validator to enumerate.

/// <summary>Records one registered refresh-token cookie by its options name, which is the realm or the default name.</summary>
internal sealed record RefreshTokenCookieRegistration(string OptionsName);

/// <summary>
/// Fails startup when two registered refresh-token cookies share a name, so one realm can never overwrite or read
/// another realm's token.
/// </summary>
internal sealed class RefreshTokenCookieNamesStartupValidator(
    IEnumerable<RefreshTokenCookieRegistration> registrations,
    IOptionsMonitor<RefreshTokenCookieOptions> optionsMonitor
) : IHeadlessStartupValidator
{
    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">Two registered refresh-token cookies share a name.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        // A request carries only a cookie's name and value, so a different Path or Domain does not tell two cookies
        // apart, and ASP.NET Core looks request cookies up without case.
        var ownersByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Repeated registration calls for one realm configure the same cookie.
        foreach (var optionsName in registrations.Select(static x => x.OptionsName).Distinct(StringComparer.Ordinal))
        {
            var cookieName = optionsMonitor.Get(optionsName).Name;

            if (!ownersByName.TryAdd(cookieName, optionsName))
            {
                throw new InvalidOperationException(
                    $"The {_Describe(ownersByName[cookieName])} and the {_Describe(optionsName)} both use the name "
                        + $"'{cookieName}'. Cookie names are compared without case, and a different Path or Domain does "
                        + $"not separate them. Set a distinct {nameof(RefreshTokenCookieOptions)}."
                        + $"{nameof(RefreshTokenCookieOptions.Name)} for each, such as '__Host-admin_session'."
                );
            }
        }

        return Task.CompletedTask;
    }

    private static string _Describe(string optionsName) =>
        optionsName.Length == 0 ? "default refresh-token cookie" : $"refresh-token cookie of realm '{optionsName}'";
}
