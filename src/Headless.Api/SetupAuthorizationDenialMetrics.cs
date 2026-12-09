// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

/// <summary>Extension members on <see cref="IServiceCollection"/> for counting authorization denials.</summary>
[PublicAPI]
public static class SetupAuthorizationDenialMetrics
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Counts each request the authorization middleware challenges or forbids on the
        /// <c>headless.api.requests.denied</c> counter of the <see cref="ApiDiagnostics.MeterName"/> meter.
        /// <c>AddHeadless()</c> calls it.
        /// </summary>
        /// <returns>The same service collection.</returns>
        /// <remarks>
        /// <para>
        /// Each measurement carries <c>headless.api.authorization.reason</c> (<c>unauthenticated</c> or
        /// <c>forbidden</c>), <c>headless.api.authorization.requirement</c> (the kind of the first failed requirement,
        /// such as <c>permission</c> or <c>roles</c>, on a forbid only), and <c>headless.api.authorization.policy</c>
        /// (the endpoint's named policies, sorted and comma-joined, when it names any). No user, tenant, path, or
        /// resource value is recorded.
        /// </para>
        /// <para>
        /// The counter does not depend on <see cref="SetupAuthorizationDenialAudit"/>: register either, or both, and
        /// each denial is counted once. It decorates the registered <see cref="IPolicyEvaluator"/>, so a custom
        /// <see cref="IAuthorizationMiddlewareResultHandler"/> registered before or after it still sees every denial
        /// counted; an <see cref="IPolicyEvaluator"/> registered after it replaces it. Code that evaluates a policy
        /// itself through <see cref="IPolicyEvaluator"/> is counted too. Calling it more than once has no further
        /// effect.
        /// </para>
        /// </remarks>
        public IServiceCollection AddHeadlessAuthorizationDenialMetrics()
        {
            if (services.IsAdded<AuthorizationDenialMetricsMarker>())
            {
                return services;
            }

            services.AddSingleton(new AuthorizationDenialMetricsMarker());
            services.AddMetrics();
            services.TryAddSingleton<AuthorizationDenialMetrics>();

            // AddAuthorization registers the default evaluator with TryAdd, so registering it here first keeps one
            // registration whichever call runs first, and the decorator always has something to wrap.
            services.TryAddTransient<IPolicyEvaluator, PolicyEvaluator>();
            services.TryDecorateWith<IPolicyEvaluator, AuthorizationDenialMetricsPolicyEvaluator>();

            return services;
        }
    }

    private sealed class AuthorizationDenialMetricsMarker;
}
