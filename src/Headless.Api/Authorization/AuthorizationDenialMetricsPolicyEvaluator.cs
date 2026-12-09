// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Counts every authorization challenge and forbid the policy evaluator returns, then returns the result unchanged.
/// </summary>
/// <remarks>
/// It decorates the policy evaluator for the same reason the denial audit does: the authorization middleware and MVC's
/// <c>AuthorizeFilter</c> both evaluate through it and hand its result straight to the result handler, so a result
/// handler the application registers in any order cannot hide a denial from the counter.
/// </remarks>
internal sealed class AuthorizationDenialMetricsPolicyEvaluator(
    IPolicyEvaluator inner,
    AuthorizationDenialMetrics metrics
) : IPolicyEvaluator
{
    private readonly IPolicyEvaluator _inner = Argument.IsNotNull(inner);
    private readonly AuthorizationDenialMetrics _metrics = Argument.IsNotNull(metrics);

    public Task<AuthenticateResult> AuthenticateAsync(AuthorizationPolicy policy, HttpContext context)
    {
        return _inner.AuthenticateAsync(policy, context);
    }

    public async Task<PolicyAuthorizationResult> AuthorizeAsync(
        AuthorizationPolicy policy,
        AuthenticateResult authenticationResult,
        HttpContext context,
        object? resource
    )
    {
        var authorizeResult = await _inner
            .AuthorizeAsync(policy, authenticationResult, context, resource)
            .ConfigureAwait(false);

        _metrics.Record(authorizeResult, context);

        return authorizeResult;
    }
}
