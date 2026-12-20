// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;

namespace Headless.Authentication;

/// <summary>
/// Declares that an MVC controller/action or Minimal API handler requires a minimum authenticator assurance level,
/// specific authentication methods, and/or a recent factor proof.
/// </summary>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequiresStepUpAttribute : Attribute, IAuthorizationRequirementData
{
    /// <summary>Minimum authenticator assurance level required. Defaults to <see cref="AssuranceLevel.Aal2"/>.</summary>
    public AssuranceLevel MinimumAssurance { get; set; } = AssuranceLevel.Aal2;

    /// <summary>Optional required <c>amr</c> method names (any one unless <see cref="RequireAllMethods"/> is set).</summary>
    public string[] RequiredMethods { get; set; } = [];

    /// <summary>When <see langword="true"/>, every method in <see cref="RequiredMethods"/> must be proved.</summary>
    public bool RequireAllMethods { get; set; }

    /// <summary>
    /// Optional maximum age in seconds since the qualifying factor(s) were proved (0 means no recency limit).
    /// Measured from factor proof timestamps, never from session creation.
    /// </summary>
    public int MaxAgeSeconds { get; set; }

    /// <inheritdoc/>
    public IEnumerable<IAuthorizationRequirement> GetRequirements()
    {
        return
        [
            new StepUpAuthorizationRequirement(
                new StepUpRequirement
                {
                    MinimumAssurance = MinimumAssurance,
                    RequiredMethods = RequiredMethods,
                    RequireAllMethods = RequireAllMethods,
                    MaxAge = MaxAgeSeconds > 0 ? TimeSpan.FromSeconds(MaxAgeSeconds) : null,
                }
            ),
        ];
    }
}
