// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// Fails the host at start when forwarding is configured so that a peer's call would be admitted by something weaker
/// than the forwarding check: an open dashboard, a policy a signed-in user already passes, or no policy at all.
/// </summary>
/// <remarks>
/// The key's length is checked by the options validator; its message never quotes the key.
/// </remarks>
internal sealed class ForwardingStartupValidator(
    IOptions<HeadlessDashboardOptions> dashboard,
    IOptionsMonitor<DashboardAuthenticationOptions> auth,
    IAuthorizationPolicyProvider policies,
    DashboardRegistration registration,
    IServiceProvider services
) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        var forwarding = dashboard.Value.Forwarding;

        if (!forwarding.IsEnabled)
        {
            return;
        }

        var config = auth.Get(SetupDashboard.AuthenticationName);

        // An open dashboard admits everyone, so a forwarded call's operator name and access would be taken on trust.
        if (
            config.Mode
            is not (
                DashboardAuthenticationMode.Basic
                or DashboardAuthenticationMode.ApiKey
                or DashboardAuthenticationMode.Host
            )
        )
        {
            throw new InvalidOperationException(
                "Dashboard forwarding cannot run under WithNoAuth(): a node would accept the operator and access any "
                    + "caller names. Configure dashboard authentication, or turn forwarding off."
            );
        }

        if (forwarding.Policy is not { } name)
        {
            return;
        }

        // A policy a signed-in user passes would let that user's browser call the node-to-node surface as a peer.
        var dashboardPolicies = new List<string?>
        {
            config.Mode == DashboardAuthenticationMode.Host ? config.Host.ViewPolicy : null,
            config.Mode == DashboardAuthenticationMode.Host ? config.Host.OperatePolicy : null,
            DashboardHostSession.ViewPolicyName(SetupDashboard.AuthenticationName),
            DashboardHostSession.OperatePolicyName(SetupDashboard.AuthenticationName),
        };

        foreach (var module in registration.Modules)
        {
            var moduleOptions = module.ResolveOptions(services);
            dashboardPolicies.Add(moduleOptions.ViewPolicy);
            dashboardPolicies.Add(moduleOptions.OperatePolicy);

            if (moduleOptions is IDashboardPayloadPolicyOptions payload)
            {
                dashboardPolicies.Add(payload.PayloadPolicy);
            }
        }

        // ASP.NET Core resolves authorization policy names ignoring case.
        if (dashboardPolicies.Exists(policy => string.Equals(policy, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Forwarding.Policy '{name}' is also a view, operate, or payload policy of the dashboard. Name a policy that "
                    + "admits only the deployment's service identity."
            );
        }

        var policy = await policies.GetPolicyAsync(name).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Forwarding.Policy names the authorization policy '{name}', which the host does not register."
            );

        foreach (var dashboardPolicyName in dashboardPolicies)
        {
            if (string.IsNullOrWhiteSpace(dashboardPolicyName))
            {
                continue;
            }

            var dashboardPolicy = await policies.GetPolicyAsync(dashboardPolicyName).ConfigureAwait(false);

            if (ReferenceEquals(policy, dashboardPolicy))
            {
                throw new InvalidOperationException(
                    $"Forwarding.Policy '{name}' resolves to the same policy instance as '{dashboardPolicyName}', "
                        + "which is a view, operate, or payload policy of the dashboard. Name a dedicated policy that "
                        + "admits only the deployment's service identity."
                );
            }
        }

        if (
            config.Mode == DashboardAuthenticationMode.Host
            && DashboardHostAuthorization.HostPolicyName(config.Host, operate: false) is null
            && ReferenceEquals(policy, await policies.GetDefaultPolicyAsync().ConfigureAwait(false))
        )
        {
            throw new InvalidOperationException(
                $"Forwarding.Policy '{name}' is the host's default authorization policy, which the dashboard uses for "
                    + "viewers when Host.ViewPolicy is unset. Name a dedicated policy that admits only the deployment's "
                    + "service identity."
            );
        }

        // Without its own schemes the policy would judge whatever the request's default authentication signed in,
        // such as an operator's cookie, and the forwarding scheme itself would evaluate the policy forever.
        if (policy.AuthenticationSchemes.Count == 0)
        {
            throw new InvalidOperationException(
                $"Forwarding.Policy '{name}' names no authentication scheme. Add the host's service-identity scheme, "
                    + "such as a client-certificate or workload-token scheme, with AddAuthenticationSchemes."
            );
        }

        if (policy.AuthenticationSchemes.Contains(ForwardingProtocol.Scheme, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Forwarding.Policy '{name}' authenticates through the '{ForwardingProtocol.Scheme}' scheme, which "
                    + "evaluates that policy. Name the host's own service-identity scheme instead."
            );
        }

        var dashboardAuthScheme = SetupDashboard.AuthenticationName;
        var dashboardSessionScheme = DashboardHostSession.SchemeName(SetupDashboard.AuthenticationName);

        if (
            policy.AuthenticationSchemes.Contains(dashboardAuthScheme, StringComparer.OrdinalIgnoreCase)
            || policy.AuthenticationSchemes.Contains(dashboardSessionScheme, StringComparer.OrdinalIgnoreCase)
        )
        {
            throw new InvalidOperationException(
                $"Forwarding.Policy '{name}' authenticates through a dashboard scheme ('{dashboardAuthScheme}' or "
                    + $"'{dashboardSessionScheme}'), which admits browser users. Name the host's own service-identity "
                    + "scheme instead."
            );
        }
    }
}
