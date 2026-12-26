// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Context;
using Headless.Permissions;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests.Grants;

public sealed class GrantedPoliciesReaderTests : TestBase
{
    private readonly IPermissionManager _permissionManager = Substitute.For<IPermissionManager>();
    private readonly IAuthorizationService _authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPermissionDefinitionManager _definitionManager = Substitute.For<IPermissionDefinitionManager>();
    private readonly PermissionManagementOptions _managementOptions = new();
    private readonly ThreadCurrentPrincipalAccessor _principalAccessor = new();
    private readonly TestCurrentTenant _currentTenant = new();
    private readonly GrantedPoliciesReader _sut;

    public GrantedPoliciesReaderTests()
    {
        _sut = _CreateSut();
        _permissionManager
            .GetAllAsync(Arg.Any<ICurrentUser>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns([]);
    }

    [Fact]
    public async Task should_return_only_granted_permissions_and_satisfied_policies()
    {
        // given
        var context = _Context("tenant-1");
        _authorizationService
            .AuthorizeAsync(context.Principal, null, "Administrator")
            .Returns(AuthorizationResult.Success());
        _authorizationService.AuthorizeAsync(context.Principal, null, "Charity").Returns(AuthorizationResult.Failed());
        _permissionManager
            .GetAllAsync(Arg.Any<ICurrentUser>(), Arg.Any<string?>(), AbortToken)
            .Returns([
                new GrantedPermissionResult("Orders.Edit", true),
                new GrantedPermissionResult("Orders.Delete", false),
            ]);

        // when
        var granted = await _sut.GetAsync(context, ["Administrator", "Charity"], AbortToken);

        // then
        granted.Should().BeEquivalentTo("Administrator", "Orders.Edit");
    }

    [Fact]
    public async Task should_check_permissions_for_the_context_principal_in_one_call()
    {
        // given
        var context = _Context("tenant-1");

        // when
        await _sut.GetAsync(context, [], AbortToken);

        // then
        await _permissionManager
            .Received(1)
            .GetAllAsync(
                Arg.Is<ICurrentUser>(user => user.Principal == context.Principal),
                Arg.Any<string?>(),
                AbortToken
            );
    }

    [Fact]
    public async Task should_evaluate_a_repeated_policy_name_once_even_when_it_fails()
    {
        // given
        var context = _Context("tenant-1");
        _authorizationService.AuthorizeAsync(context.Principal, null, "Charity").Returns(AuthorizationResult.Failed());

        // when
        await _sut.GetAsync(context, ["Charity", "Charity"], AbortToken);

        // then
        await _authorizationService.Received(1).AuthorizeAsync(context.Principal, null, "Charity");
    }

    [Fact]
    public async Task should_propagate_when_a_listed_policy_is_unknown()
    {
        // given
        var context = _Context("tenant-1");
        _authorizationService
            .AuthorizeAsync(context.Principal, null, "Typo")
            .ThrowsAsync(new InvalidOperationException("No policy found: Typo."));

        // when
        var act = () => _sut.GetAsync(context, ["Typo"], AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_evaluate_under_context_identity_and_restore_ambient_identity_afterwards()
    {
        // given
        var ambient = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "ambient")], "test"));
        var issued = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "issued")], "test"));
        using var ambientPrincipal = _principalAccessor.Change(ambient);
        using var ambientTenant = _currentTenant.Change("ambient-tenant");

        ClaimsPrincipal? principalDuringCheck = null;
        string? tenantDuringCheck = null;
        _authorizationService
            .AuthorizeAsync(issued, null, "Administrator")
            .Returns(_ =>
            {
                principalDuringCheck = _principalAccessor.Principal;
                tenantDuringCheck = _currentTenant.Id;
                return AuthorizationResult.Success();
            });

        // when
        await _sut.GetAsync(new PrincipalContext(issued, "issued-tenant"), ["Administrator"], AbortToken);

        // then
        principalDuringCheck.Should().BeSameAs(issued);
        tenantDuringCheck.Should().Be("issued-tenant");
        _principalAccessor.Principal.Should().BeSameAs(ambient);
        _currentTenant.Id.Should().Be("ambient-tenant");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("perm:")]
    public async Task should_decide_permission_named_policies_from_the_batch_read(string? prefix)
    {
        // given
        _managementOptions.PolicyNamePrefix = prefix;
        var sut = _CreateSut();
        _Define("Orders.Edit");
        _Define("Orders.Delete");
        var context = _Context("tenant-1");
        _permissionManager
            .GetAllAsync(Arg.Any<ICurrentUser>(), Arg.Any<string?>(), AbortToken)
            .Returns([
                new GrantedPermissionResult("Orders.Edit", true),
                new GrantedPermissionResult("Orders.Delete", false),
            ]);

        // when
        var granted = await sut.GetAsync(context, [prefix + "Orders.Edit", prefix + "Orders.Delete"], AbortToken);

        // then - the same names as evaluating each policy, without a grant check per policy
        granted.Should().BeEquivalentTo(new[] { prefix + "Orders.Edit", "Orders.Edit" }.Distinct());
        await _authorizationService.DidNotReceiveWithAnyArgs().AuthorizeAsync(default!, default, default(string)!);
        await _permissionManager
            .Received(1)
            .GetAllAsync(Arg.Any<ICurrentUser>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_evaluate_a_registered_policy_that_shares_a_permission_name()
    {
        // given - a registered policy wins over the permission of the same name
        var authorizationOptions = new AuthorizationOptions();
        authorizationOptions.AddPolicy("Orders.Edit", policy => policy.RequireRole("admin"));
        var sut = _CreateSut(authorizationOptions);
        _Define("Orders.Edit");
        var context = _Context("tenant-1");
        _authorizationService
            .AuthorizeAsync(context.Principal, null, "Orders.Edit")
            .Returns(AuthorizationResult.Failed());

        _permissionManager
            .GetAllAsync(Arg.Any<ICurrentUser>(), Arg.Any<string?>(), AbortToken)
            .Returns([new GrantedPermissionResult("Orders.Edit", true)]);

        // when
        var granted = await sut.GetAsync(context, ["Orders.Edit"], AbortToken);

        // then - the failed policy stays refused even though the permission of the same name is granted
        await _authorizationService.Received(1).AuthorizeAsync(context.Principal, null, "Orders.Edit");
        granted.Should().NotContain("Orders.Edit");
    }

    private GrantedPoliciesReader _CreateSut(AuthorizationOptions? authorizationOptions = null)
    {
        var policyProvider = new PermissionPolicyProvider(
            Options.Create(authorizationOptions ?? new AuthorizationOptions()),
            _definitionManager,
            Options.Create(_managementOptions)
        );

        return new GrantedPoliciesReader(
            _permissionManager,
            _authorizationService,
            policyProvider,
            _currentTenant,
            _principalAccessor
        );
    }

    private void _Define(string name)
    {
        var permission = new PermissionGroupDefinition("TestGroup").AddChild(Permission.FromRuntimeName(name));
        _definitionManager.FindAsync(name, Arg.Any<CancellationToken>()).Returns(permission);
    }

    private static PrincipalContext _Context(string? tenantId)
    {
        return new PrincipalContext(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1")], "test")),
            tenantId
        );
    }
}
