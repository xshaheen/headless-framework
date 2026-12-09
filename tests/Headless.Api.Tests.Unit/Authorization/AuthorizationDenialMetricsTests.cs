// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using Headless.Api;
using Headless.AuditLog;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Tests.Authorization;

public sealed class AuthorizationDenialMetricsTests : TestBase
{
    private const string _Instrument = "headless.api.requests.denied";
    private const string _ReasonTag = "headless.api.authorization.reason";
    private const string _RequirementTag = "headless.api.authorization.requirement";
    private const string _PolicyTag = "headless.api.authorization.policy";
    private const string _Permission = "Orders.Edit";
    private const string _GrantedPermissionClaim = "test_permission";

    [Fact]
    public async Task should_count_unauthenticated_denial_of_permission_endpoint()
    {
        // given
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        var result = await host.AuthorizeAsync(_Anonymous(), _Permission);

        // then
        result.Challenged.Should().BeTrue();
        var (value, tags) = host.Measurements.Should().ContainSingle().Subject;
        value.Should().Be(1);
        tags.Should()
            .Equal(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [_ReasonTag] = "unauthenticated",
                    [_PolicyTag] = _Permission,
                }
            );
    }

    [Fact]
    public async Task should_count_forbidden_denial_with_permission_policy_and_requirement_kind()
    {
        // given
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        var result = await host.AuthorizeAsync(_SignedIn(), _Permission);

        // then
        result.Forbidden.Should().BeTrue();
        host.Measurements.Should()
            .ContainSingle()
            .Which.Tags.Should()
            .Equal(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [_ReasonTag] = "forbidden",
                    [_RequirementTag] = "permission",
                    [_PolicyTag] = _Permission,
                }
            );
    }

    [Fact]
    public async Task should_not_count_allowed_request()
    {
        // given
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        var result = await host.AuthorizeAsync(_SignedIn(new Claim(_GrantedPermissionClaim, _Permission)), _Permission);

        // then
        result.Succeeded.Should().BeTrue();
        host.Measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task should_name_built_in_requirement_kind_without_its_suffix()
    {
        // given: RequireRole adds ASP.NET Core's RolesAuthorizationRequirement.
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        await host.AuthorizeAsync(_SignedIn(), "Admins");

        // then
        host.Measurements.Should().ContainSingle().Which.Tags[_RequirementTag].Should().Be("roles");
    }

    [Theory]
    [InlineData("Tenant", "tenant")]
    [InlineData("Bare", "requirement")]
    [InlineData("Generic", "scope")]
    [InlineData("Locked", "locked")]
    [InlineData("Suspended", "account_status")]
    public async Task should_derive_requirement_kind_from_the_type_name(string policy, string expectedKind)
    {
        // given: TenantRequirement has no handler registered here, so it always fails; Requirement keeps its name
        // because stripping the suffix would leave nothing; ScopeRequirement<T> drops its generic arity. Locked and
        // Suspended fail through context.Fail, which reports no pending requirement, so the kind comes from the
        // failing handler: its AuthorizationHandler<TRequirement> type argument, else its own name.
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        await host.AuthorizeAsync(_SignedIn(), policy);

        // then
        host.Measurements.Should().ContainSingle().Which.Tags[_RequirementTag].Should().Be(expectedKind);
    }

    [Fact]
    public async Task should_tag_every_named_policy_of_the_endpoint_sorted_and_omit_the_tag_without_one()
    {
        // given
        await using var host = MeteredHost.Create(services => services.AddHeadlessAuthorizationDenialMetrics());

        // when
        await host.AuthorizeAsync(_SignedIn(), _Permission, "Admins", _Permission);
        await host.AuthorizeAsync(_Anonymous());

        // then
        host.Measurements.Should().HaveCount(2);
        host.Measurements[0].Tags[_PolicyTag].Should().Be("Admins,Orders.Edit");
        host.Measurements[1].Tags.Should().NotContainKey(_PolicyTag);
        host.Measurements[1].Tags[_ReasonTag].Should().Be("unauthenticated");
    }

    [Fact]
    public async Task should_count_once_when_registered_twice_and_alongside_denial_audit()
    {
        // given
        await using var host = MeteredHost.Create(services =>
        {
            services.AddSingleton(Substitute.For<IAuditLogWriter<object>>());
            services.AddHeadlessAuthorizationDenialMetrics();
            services.AddHeadlessAuthorizationDenialAudit<object>();
            services.AddHeadlessAuthorizationDenialMetrics();
        });

        // when
        await host.AuthorizeAsync(_SignedIn(), _Permission);

        // then
        host.Measurements.Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_count_when_only_denial_audit_is_registered()
    {
        // given: the counter is its own registration, so audit alone does not turn it on.
        await using var host = MeteredHost.Create(services =>
        {
            services.AddSingleton(Substitute.For<IAuditLogWriter<object>>());
            services.AddHeadlessAuthorizationDenialAudit<object>();
        });

        // when
        await host.AuthorizeAsync(_SignedIn(), _Permission);

        // then
        host.Measurements.Should().BeEmpty();
    }

    [Fact]
    public void should_subscribe_the_api_meter()
    {
        // given
        var builder = Substitute.For<MeterProviderBuilder>();
        builder.AddMeter(Arg.Any<string[]>()).Returns(builder);

        // when
        var returned = builder.AddApiInstrumentation();

        // then
        returned.Should().BeSameAs(builder);
        builder.Received(1).AddMeter(Arg.Is<string[]>(names => names.SequenceEqual(new[] { "Headless.Api" })));
    }

    private static ClaimsPrincipal _Anonymous()
    {
        return new ClaimsPrincipal(new ClaimsIdentity());
    }

    private static ClaimsPrincipal _SignedIn(params Claim[] claims)
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), .. claims], "Test"));
    }

    /// <summary>A service provider with a permission policy, a role policy, and a meter listener on its meters.</summary>
    private sealed class MeteredHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(long Value, Dictionary<string, string?> Tags)> _measurements = new();

        private MeteredHost(ServiceProvider provider)
        {
            _provider = provider;
            var meterFactory = provider.GetRequiredService<IMeterFactory>();

            // A listener hears every meter in the process, so it listens only to this host's factory.
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (
                    ReferenceEquals(instrument.Meter.Scope, meterFactory)
                    && string.Equals(instrument.Name, _Instrument, StringComparison.Ordinal)
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, value, tags, _) =>
                {
                    var copy = new Dictionary<string, string?>(StringComparer.Ordinal);

                    foreach (var tag in tags)
                    {
                        copy[tag.Key] = tag.Value as string;
                    }

                    _measurements.Enqueue((value, copy));
                }
            );
            _listener.Start();
        }

        public IReadOnlyList<(long Value, Dictionary<string, string?> Tags)> Measurements => [.. _measurements];

        public static MeteredHost Create(Action<IServiceCollection> configure)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMetrics();
            configure(services);
            services
                .AddAuthorizationBuilder()
                .AddPolicy(_Permission, policy => policy.AddRequirements(new PermissionRequirement(_Permission)))
                .AddPolicy("Admins", policy => policy.RequireRole("admin"))
                .AddPolicy("Tenant", policy => policy.AddRequirements(new TenantRequirement()))
                .AddPolicy("Bare", policy => policy.AddRequirements(new Requirement()))
                .AddPolicy("Generic", policy => policy.AddRequirements(new ScopeRequirement<int>()))
                .AddPolicy("Locked", policy => policy.AddRequirements(new LockedRequirement()))
                .AddPolicy("Suspended", policy => policy.AddRequirements(new SuspendedRequirement()));
            services.AddSingleton<IAuthorizationHandler, PermissionRequirementHandler>();
            services.AddSingleton<IAuthorizationHandler, LockedRequirementHandler>();
            services.AddSingleton<IAuthorizationHandler, AccountStatusHandler>();

            return new MeteredHost(services.BuildServiceProvider());
        }

        public async Task<PolicyAuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, params string[] policies)
        {
            IAuthorizeData[] authorizeData =
                policies.Length == 0
                    ? [new AuthorizeAttribute()]
                    : [.. policies.Select(name => new AuthorizeAttribute(name))];
            var endpoint = new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(authorizeData.Cast<object>()),
                "orders"
            );
            var context = new DefaultHttpContext { RequestServices = _provider, User = user };
            context.SetEndpoint(endpoint);

            var policyProvider = _provider.GetRequiredService<IAuthorizationPolicyProvider>();
            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData);
            var authentication =
                user.Identity?.IsAuthenticated == true
                    ? AuthenticateResult.Success(new AuthenticationTicket(user, "Test"))
                    : AuthenticateResult.NoResult();

            var evaluator = _provider.GetRequiredService<IPolicyEvaluator>();

            return await evaluator.AuthorizeAsync(policy!, authentication, context, resource: context);
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            await _provider.DisposeAsync();
        }
    }

    /// <summary>Stands in for a permission requirement: its kind is named after the type, without the suffix.</summary>
    private sealed class PermissionRequirement(string name) : IAuthorizationRequirement
    {
        public string Name { get; } = name;
    }

    private sealed class Requirement : IAuthorizationRequirement;

    private sealed class ScopeRequirement<T> : IAuthorizationRequirement;

    private sealed class LockedRequirement : IAuthorizationRequirement;

    private sealed class LockedRequirementHandler : AuthorizationHandler<LockedRequirement>
    {
        protected override Task HandleRequirementAsync(
            AuthorizationHandlerContext context,
            LockedRequirement requirement
        )
        {
            context.Fail(new AuthorizationFailureReason(this, "The account is locked."));

            return Task.CompletedTask;
        }
    }

    private sealed class SuspendedRequirement : IAuthorizationRequirement;

    private sealed class AccountStatusHandler : IAuthorizationHandler
    {
        public Task HandleAsync(AuthorizationHandlerContext context)
        {
            if (context.Requirements.OfType<SuspendedRequirement>().Any())
            {
                context.Fail(new AuthorizationFailureReason(this, "The account is suspended."));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class PermissionRequirementHandler : AuthorizationHandler<PermissionRequirement>
    {
        protected override Task HandleRequirementAsync(
            AuthorizationHandlerContext context,
            PermissionRequirement requirement
        )
        {
            if (context.User.HasClaim(_GrantedPermissionClaim, requirement.Name))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
