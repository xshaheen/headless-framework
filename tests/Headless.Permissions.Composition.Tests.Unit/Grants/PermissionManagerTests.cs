// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using NSubstitute.ExceptionExtensions;

namespace Tests.Grants;

public sealed class PermissionManagerTests : TestBase
{
    private readonly IPermissionDefinitionManager _definitionManager;
    private readonly IPermissionGrantProviderManager _grantProviderManager;
    private readonly IPermissionGrantStore _grantStore;
    private readonly ICurrentTenant _currentTenant;
    private readonly IPermissionErrorsDescriptor _errorsDescriptor;
    private readonly IBus _bus;
    private readonly IHostIdentityAccessor _hostIdentity;
    private readonly PermissionManager _sut;

    public PermissionManagerTests()
    {
        _definitionManager = Substitute.For<IPermissionDefinitionManager>();
        _grantProviderManager = Substitute.For<IPermissionGrantProviderManager>();
        _grantStore = Substitute.For<IPermissionGrantStore>();
        _currentTenant = Substitute.For<ICurrentTenant>();
        _errorsDescriptor = Substitute.For<IPermissionErrorsDescriptor>();
        _bus = Substitute.For<IBus>();
        _hostIdentity = Substitute.For<IHostIdentityAccessor>();
        _hostIdentity.HostName.Returns("prod/orders-7d");

        _sut = new PermissionManager(
            _definitionManager,
            _grantProviderManager,
            _grantStore,
            _errorsDescriptor,
            _hostIdentity,
            _currentTenant,
            _bus
        );
    }

    [Fact]
    public async Task should_refuse_a_null_permission_in_a_batch()
    {
        // when
        Func<Task>[] acts =
        [
            async () => await _sut.GetAllAsync([null!], Substitute.For<ICurrentUser>(), cancellationToken: AbortToken),
            async () => await _sut.GetVersionedAsync([null!], "Role", "admin", AbortToken),
            async () => await _sut.SetAndCommitAsync([null!], "Role", "admin", isGranted: true, AbortToken),
            async () => await _sut.UnsetAndCommitAsync([null!], "Role", "admin", AbortToken),
        ];

        // then
        foreach (var act in acts)
        {
            await act.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_a_targets_version_and_return_the_saved_token_or_reject_a_stale_save(bool stale)
    {
        var permission = _CreatePermission("Orders.View");
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([permission]);
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns("Role");
        _grantProviderManager.ValueProviders.Returns([provider]);
        provider
            .GetVersionedAsync(Arg.Any<IReadOnlyList<PermissionDefinition>>(), "admin", AbortToken)
            .Returns(
                new VersionedPermissionGrants(
                    new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Orders.View"] = true },
                    "current"
                )
            );
        _errorsDescriptor
            .VersionMismatch("Role")
            .Returns(new DefaultPermissionErrorsDescriptor().VersionMismatch("Role"));
        var saveCall = provider.SetVersionedAsync(
            Arg.Any<IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>>>(),
            "admin",
            "current",
            AbortToken
        );
        if (stale)
        {
            saveCall.ThrowsAsync(new System.Data.DBConcurrencyException("changed"));
        }
        else
        {
            saveCall.Returns("committed");
        }

        var read = await _sut.GetVersionedAsync(
            [Permission.FromRuntimeName("Orders.View")],
            "Role",
            "admin",
            AbortToken
        );
        read.Version.Should().Be("current");
        read.Grants["Orders.View"].Should().BeTrue();
        var save = () =>
            _sut.SetVersionedAndCommitAsync(
                new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Orders.View"] = false },
                "Role",
                "admin",
                read.Version,
                AbortToken
            );
        if (stale)
        {
            var exception = (await save.Should().ThrowExactlyAsync<VersionMismatchException>()).Which;
            exception.Error.Code.Should().Be("g:permission_version_mismatch");
            await _bus.DidNotReceive()
                .PublishAsync(
                    PermissionTopics.GrantChanged,
                    Arg.Any<PermissionGrantChangedMessage>(),
                    Arg.Any<PublishOptions>(),
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            (await save()).Should().Be("committed");
            await _bus.Received(1)
                .PublishAsync(
                    PermissionTopics.GrantChanged,
                    Arg.Any<PermissionGrantChangedMessage>(),
                    Arg.Any<PublishOptions>(),
                    CancellationToken.None
                );
        }
    }

    #region GetAsync - Single Permission

    [Fact]
    public async Task should_return_not_granted_for_disabled_permission()
    {
        // given
        const string permissionName = "Users.Create";
        var currentUser = Substitute.For<ICurrentUser>();
        var disabledPermission = _CreatePermission(permissionName, isEnabled: false);

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(disabledPermission);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Name.Should().Be(permissionName);
        result.IsGranted.Should().BeFalse();
        result.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_not_granted_for_undefined_permission()
    {
        // given
        const string permissionName = "NonExistent.Permission";
        var currentUser = Substitute.For<ICurrentUser>();

        _definitionManager.FindAsync(permissionName, AbortToken).Returns((PermissionDefinition?)null);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Name.Should().Be(permissionName);
        result.IsGranted.Should().BeFalse();
        result.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task should_check_all_providers_for_permission()
    {
        // given
        const string permissionName = "Users.Create";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(permissionName);

        var provider1 = Substitute.For<IPermissionGrantProvider>();
        provider1.Name.Returns("Role");
        provider1
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([permissionName], ["admin"], PermissionGrantStatus.Undefined)
            );

        var provider2 = Substitute.For<IPermissionGrantProvider>();
        provider2.Name.Returns("User");
        provider2
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([permissionName], ["user-123"], PermissionGrantStatus.Granted)
            );

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider1, provider2]);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then - each provider is evaluated exactly once per check; the denial and grant passes share the results
        result.IsGranted.Should().BeTrue();
        await provider1
            .Received(1)
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken);
        await provider2
            .Received(1)
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken);
    }

    [Fact]
    public async Task should_apply_explicit_deny_over_grant()
    {
        // given - AWS IAM semantics: explicit deny overrides grant
        const string permissionName = "Users.Delete";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(permissionName);

        var grantProvider = Substitute.For<IPermissionGrantProvider>();
        grantProvider.Name.Returns("Role");
        grantProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([permissionName], ["admin"], PermissionGrantStatus.Granted)
            );

        var denyProvider = Substitute.For<IPermissionGrantProvider>();
        denyProvider.Name.Returns("User");
        denyProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult(
                    [permissionName],
                    ["user-123"],
                    PermissionGrantStatus.Prohibited
                )
            );

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([grantProvider, denyProvider]);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.IsGranted.Should().BeFalse("explicit deny should override grant");
        result.Providers.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_refuse_a_denied_permission_when_the_denying_provider_runs_first_or_last(
        bool denyFirst,
        bool readAll
    )
    {
        // given
        var currentUser = Substitute.For<ICurrentUser>();
        var grant = _Provider(
            currentUser,
            "Role",
            ("Orders.Delete", _Granted("admin")),
            ("Orders.Read", _Granted("admin"))
        );
        var deny = _Provider(
            currentUser,
            "User",
            ("Orders.Delete", _Prohibited("u1")),
            ("Orders.Read", _Granted("u1"))
        );
        IPermissionGrantProvider[] providers = denyFirst ? [deny, grant] : [grant, deny];
        _grantProviderManager.ValueProviders.Returns(providers);
        _Define(_CreatePermission("Orders.Delete"), _CreatePermission("Orders.Read"));

        // when
        var results = readAll
            ? await _sut.GetAllAsync(currentUser, cancellationToken: AbortToken)
            :
            [
                await _sut.GetAsync(
                    Permission.FromRuntimeName("Orders.Delete"),
                    currentUser,
                    cancellationToken: AbortToken
                ),
                await _sut.GetAsync(
                    Permission.FromRuntimeName("Orders.Read"),
                    currentUser,
                    cancellationToken: AbortToken
                ),
            ];

        // then: the denied permission names no provider, and the granted one names each in provider order
        results.Select(x => x.Name).Should().Equal("Orders.Delete", "Orders.Read");
        results[0].IsGranted.Should().BeFalse();
        results[0].Providers.Should().BeEmpty();
        results[1].IsGranted.Should().BeTrue();
        results[1].Providers.Select(x => x.Name).Should().Equal(providers.Select(x => x.Name));
        results[1].Providers.SelectMany(x => x.Keys).Should().Equal(denyFirst ? ["u1", "admin"] : ["admin", "u1"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_ignore_a_status_for_a_name_that_was_not_asked_when_deciding(bool readAll)
    {
        // given: a custom provider that answers for names beyond the request, one differing only by case
        var currentUser = Substitute.For<ICurrentUser>();
        var custom = _Provider(
            currentUser,
            "Custom",
            ("ORDERS.READ", _Prohibited("k")),
            ("Orders.Other", _Prohibited("k")),
            ("Orders.Read", _Granted("k"))
        );
        _grantProviderManager.ValueProviders.Returns([custom]);
        _Define(_CreatePermission("Orders.Read"));

        // when
        var result = readAll
            ? (await _sut.GetAllAsync(currentUser, cancellationToken: AbortToken)).Should().ContainSingle().Which
            : await _sut.GetAsync(
                Permission.FromRuntimeName("Orders.Read"),
                currentUser,
                cancellationToken: AbortToken
            );

        // then
        result.IsGranted.Should().BeTrue();
        result.Providers.Should().ContainSingle().Which.Keys.Should().Equal("k");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_grant_from_a_differently_cased_name(bool readAll)
    {
        // given
        var currentUser = Substitute.For<ICurrentUser>();
        var custom = _Provider(currentUser, "Custom", ("orders.read", _Granted("k")));
        _grantProviderManager.ValueProviders.Returns([custom]);
        _Define(_CreatePermission("Orders.Read"));

        // when
        var result = readAll
            ? (await _sut.GetAllAsync(currentUser, cancellationToken: AbortToken)).Should().ContainSingle().Which
            : await _sut.GetAsync(
                Permission.FromRuntimeName("Orders.Read"),
                currentUser,
                cancellationToken: AbortToken
            );

        // then
        result.IsGranted.Should().BeFalse();
        result.Providers.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_ignore_a_denial_from_a_provider_the_permission_excludes(bool readAll)
    {
        // given: both permissions go to both providers, and only one of them accepts the denying provider
        var currentUser = Substitute.For<ICurrentUser>();
        var restricted = _CreatePermission("Orders.Read");
        restricted.Providers.Add("Role");
        var open = _CreatePermission("Orders.Delete");
        var deny = _Provider(
            currentUser,
            "User",
            ("Orders.Read", _Prohibited("u1")),
            ("Orders.Delete", _Prohibited("u1"))
        );
        var grant = _Provider(
            currentUser,
            "Role",
            ("Orders.Read", _Granted("admin")),
            ("Orders.Delete", _Granted("admin"))
        );
        _grantProviderManager.ValueProviders.Returns([deny, grant]);
        _Define(restricted, open);

        // when
        var results = readAll
            ? await _sut.GetAllAsync(currentUser, cancellationToken: AbortToken)
            :
            [
                await _sut.GetAsync(
                    Permission.FromRuntimeName("Orders.Read"),
                    currentUser,
                    cancellationToken: AbortToken
                ),
                await _sut.GetAsync(
                    Permission.FromRuntimeName("Orders.Delete"),
                    currentUser,
                    cancellationToken: AbortToken
                ),
            ];

        // then
        results[0].IsGranted.Should().BeTrue();
        results[0].Providers.Select(x => x.Name).Should().Equal("Role");
        results[1].IsGranted.Should().BeFalse();
        results[1].Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_granted_when_any_provider_grants()
    {
        // given
        const string permissionName = "Users.Read";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(permissionName);

        var provider1 = Substitute.For<IPermissionGrantProvider>();
        provider1.Name.Returns("Role");
        provider1
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([permissionName], ["admin"], PermissionGrantStatus.Granted)
            );

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider1]);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task should_include_provider_info_in_result()
    {
        // given
        const string permissionName = "Users.Read";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(permissionName);

        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns("Role");
        provider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult(
                    [permissionName],
                    ["admin", "editor"],
                    PermissionGrantStatus.Granted
                )
            );

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider]);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Providers.Should().ContainSingle();
        result.Providers[0].Name.Should().Be("Role");
        result.Providers[0].Keys.Should().BeEquivalentTo(["admin", "editor"]);
    }

    [Fact]
    public async Task should_filter_by_provider_name()
    {
        // given
        const string permissionName = "Users.Read";
        const string targetProvider = "Role";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(permissionName);

        var roleProvider = Substitute.For<IPermissionGrantProvider>();
        roleProvider.Name.Returns("Role");
        roleProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([permissionName], ["admin"], PermissionGrantStatus.Granted)
            );

        var userProvider = Substitute.For<IPermissionGrantProvider>();
        userProvider.Name.Returns("User");

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([roleProvider, userProvider]);

        // when
        var result = await _sut.GetAsync(
            Permission.FromRuntimeName(permissionName),
            currentUser,
            targetProvider,
            AbortToken
        );

        // then
        result.IsGranted.Should().BeTrue();
        await userProvider
            .DidNotReceive()
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken);
    }

    [Fact]
    public async Task should_evaluate_child_independently_when_parent_and_dependencies_are_not_granted()
    {
        // given — child has both a Parent and advisory DependsOn prerequisites, neither of which is granted
        var group = new PermissionGroupDefinition("Orders");
        var parent = group.AddChild(Permission.FromRuntimeName("Orders.Manage"));
        var prereq = group.AddChild(Permission.FromRuntimeName("Payments.View"));
        var child = parent
            .AddChild(Permission.FromRuntimeName("Orders.Refund"))
            .AddDependency(Permission.FromRuntimeName(prereq.Name))
            .WithSecurityCritical();
        var currentUser = Substitute.For<ICurrentUser>();

        var roleProvider = Substitute.For<IPermissionGrantProvider>();
        roleProvider.Name.Returns("Role");
        roleProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(callInfo =>
            {
                var requested = callInfo.Arg<IReadOnlyCollection<PermissionDefinition>>();
                var statuses = new MultiplePermissionGrantStatusResult();

                foreach (var p in requested)
                {
                    statuses.Add(
                        p.Name,
                        string.Equals(p.Name, child.Name, StringComparison.Ordinal)
                            ? PermissionGrantResult.Granted(["refund-agent"])
                            : PermissionGrantResult.Undefined([])
                    );
                }

                return statuses;
            });

        _definitionManager.FindAsync(child.Name, AbortToken).Returns(child);
        _definitionManager.FindAsync(parent.Name, AbortToken).Returns(parent);
        _definitionManager.FindAsync(prereq.Name, AbortToken).Returns(prereq);
        _grantProviderManager.ValueProviders.Returns([roleProvider]);

        // when
        var childGranted = await _sut.IsGrantedAsync(currentUser, Permission.FromRuntimeName(child.Name), AbortToken);
        var parentGranted = await _sut.IsGrantedAsync(currentUser, Permission.FromRuntimeName(parent.Name), AbortToken);
        var prereqGranted = await _sut.IsGrantedAsync(currentUser, Permission.FromRuntimeName(prereq.Name), AbortToken);
        await _sut.SetAndCommitAsync(
            Permission.FromRuntimeName(child.Name),
            "Role",
            "refund-agent",
            isGranted: true,
            AbortToken
        );

        // then — runtime evaluation and writes stay flat; Parent and DependsOn are advisory only
        childGranted.Should().BeTrue();
        parentGranted.Should().BeFalse();
        prereqGranted.Should().BeFalse();
        await roleProvider.Received(1).SetAsync(child, "refund-agent", true, AbortToken);
    }

    [Fact]
    public async Task should_keep_prohibited_child_denied_even_when_parent_and_dependencies_are_granted()
    {
        // given — parent and dependency are granted, but the child itself is explicitly prohibited
        var group = new PermissionGroupDefinition("Orders");
        var parent = group.AddChild(Permission.FromRuntimeName("Orders.Manage"));
        var prereq = group.AddChild(Permission.FromRuntimeName("Payments.View"));
        var child = parent
            .AddChild(Permission.FromRuntimeName("Orders.Refund"))
            .AddDependency(Permission.FromRuntimeName(prereq.Name))
            .WithSecurityCritical();
        var currentUser = Substitute.For<ICurrentUser>();

        var roleProvider = Substitute.For<IPermissionGrantProvider>();
        roleProvider.Name.Returns("Role");
        roleProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(callInfo =>
            {
                var requested = callInfo.Arg<IReadOnlyCollection<PermissionDefinition>>();
                var statuses = new MultiplePermissionGrantStatusResult();

                foreach (var p in requested)
                {
                    statuses.Add(p.Name, PermissionGrantResult.Granted(["admin"]));
                }

                return statuses;
            });

        var userProvider = Substitute.For<IPermissionGrantProvider>();
        userProvider.Name.Returns("User");
        userProvider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(callInfo =>
            {
                var requested = callInfo.Arg<IReadOnlyCollection<PermissionDefinition>>();
                var statuses = new MultiplePermissionGrantStatusResult();

                foreach (var p in requested)
                {
                    statuses.Add(
                        p.Name,
                        string.Equals(p.Name, child.Name, StringComparison.Ordinal)
                            ? PermissionGrantResult.Prohibited(["user-1"])
                            : PermissionGrantResult.Undefined([])
                    );
                }

                return statuses;
            });

        _definitionManager.FindAsync(child.Name, AbortToken).Returns(child);
        _definitionManager.FindAsync(parent.Name, AbortToken).Returns(parent);
        _definitionManager.FindAsync(prereq.Name, AbortToken).Returns(prereq);
        _grantProviderManager.ValueProviders.Returns([roleProvider, userProvider]);

        // when
        var childResult = await _sut.GetAsync(
            Permission.FromRuntimeName(child.Name),
            currentUser,
            cancellationToken: AbortToken
        );
        var parentResult = await _sut.GetAsync(
            Permission.FromRuntimeName(parent.Name),
            currentUser,
            cancellationToken: AbortToken
        );
        var prereqResult = await _sut.GetAsync(
            Permission.FromRuntimeName(prereq.Name),
            currentUser,
            cancellationToken: AbortToken
        );

        // then — deny-wins holds regardless of granted parent or dependencies
        childResult.IsGranted.Should().BeFalse();
        childResult.Providers.Should().BeEmpty();
        parentResult.IsGranted.Should().BeTrue();
        prereqResult.IsGranted.Should().BeTrue();
    }

    #endregion

    #region GetAllAsync - Multiple Permissions

    [Fact]
    public async Task should_validate_permission_names_not_null()
    {
        // given
        var currentUser = Substitute.For<ICurrentUser>();

        // when
        var act = () => _sut.GetAllAsync(null!, currentUser, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_validate_current_user_not_null()
    {
        // given
        string[] names = ["Users.Create"];

        // when
        var act = () =>
            _sut.GetAllAsync([.. names.Select(Permission.FromRuntimeName)], null!, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_return_empty_for_empty_names()
    {
        // given
        var currentUser = Substitute.For<ICurrentUser>();
        string[] emptyNames = [];

        // when
        var result = await _sut.GetAllAsync(
            [.. emptyNames.Select(Permission.FromRuntimeName)],
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_one_result_per_name_when_names_repeat()
    {
        // given — the real User provider, which keys its statuses by name
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(new UserId("42"));
        _definitionManager.FindAsync("Users.Create", AbortToken).Returns(_CreatePermission("Users.Create"));
        _definitionManager.FindAsync("Missing", AbortToken).Returns((PermissionDefinition?)null);
        _grantStore
            .IsGrantedAsync(Arg.Any<IReadOnlyList<string>>(), "User", "42", AbortToken)
            .Returns(
                new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal)
                {
                    ["Users.Create"] = PermissionGrantStatus.Granted,
                }
            );
        _grantProviderManager.ValueProviders.Returns([new UserPermissionGrantProvider(_grantStore)]);

        // when
        var result = await _sut.GetAllAsync(
            [
                Permission.FromRuntimeName("Users.Create"),
                Permission.FromRuntimeName("Missing"),
                Permission.FromRuntimeName("Users.Create"),
                Permission.FromRuntimeName("Missing"),
            ],
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Select(x => (x.Name, x.IsGranted)).Should().Equal(("Users.Create", true), ("Missing", false));
    }

    [Fact]
    public async Task should_handle_undefined_in_batch()
    {
        // given
        const string definedPermission = "Users.Create";
        const string undefinedPermission = "NonExistent.Permission";
        var currentUser = Substitute.For<ICurrentUser>();
        var permission = _CreatePermission(definedPermission);

        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns("Role");
        provider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, AbortToken)
            .Returns(
                new MultiplePermissionGrantStatusResult([definedPermission], ["admin"], PermissionGrantStatus.Granted)
            );

        _definitionManager.FindAsync(definedPermission, AbortToken).Returns(permission);
        _definitionManager.FindAsync(undefinedPermission, AbortToken).Returns((PermissionDefinition?)null);
        _grantProviderManager.ValueProviders.Returns([provider]);

        // when
        var result = await _sut.GetAllAsync(
            [Permission.FromRuntimeName(definedPermission), Permission.FromRuntimeName(undefinedPermission)],
            currentUser,
            cancellationToken: AbortToken
        );

        // then
        result.Should().HaveCount(2);
        result.Should().Contain(x => x.Name == definedPermission && x.IsGranted);
        result.Should().Contain(x => x.Name == undefinedPermission && !x.IsGranted);
    }

    #endregion

    #region SetAsync - Single Permission

    [Fact]
    public async Task should_throw_when_setting_undefined()
    {
        // given
        const string permissionName = "NonExistent.Permission";
        var errorDescriptor = new ConflictError("test", "Permission not defined");

        _definitionManager.FindAsync(permissionName, AbortToken).Returns((PermissionDefinition?)null);
        _errorsDescriptor.PermissionIsNotDefined(permissionName).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(Permission.FromRuntimeName(permissionName), "Role", "admin", true, AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_throw_when_setting_disabled()
    {
        // given
        const string permissionName = "Users.Create";
        var disabledPermission = _CreatePermission(permissionName, isEnabled: false);
        var errorDescriptor = new ConflictError("test", "Permission disabled");

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(disabledPermission);
        _errorsDescriptor.PermissionDisabled(permissionName).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(Permission.FromRuntimeName(permissionName), "Role", "admin", true, AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_throw_when_provider_not_allowed()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "NotAllowedProvider";
        var permission = _CreatePermission(permissionName);
        permission.Providers.Add("Role");
        permission.Providers.Add("User");
        var errorDescriptor = new ConflictError("test", "Provider not allowed");

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);

        _errorsDescriptor.PermissionProviderNotDefined(permissionName, providerName).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(Permission.FromRuntimeName(permissionName), providerName, "key", true, AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_throw_when_provider_not_found()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "NonExistentProvider";
        var permission = _CreatePermission(permissionName);
        var errorDescriptor = new ConflictError("test", "Provider not found");

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([]);
        _errorsDescriptor.PermissionsProviderNotFound(providerName).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(Permission.FromRuntimeName(permissionName), providerName, "key", true, AbortToken);

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    #endregion

    #region SetAsync - Multiple Permissions

    [Fact]
    public async Task should_set_multiple_at_once()
    {
        // given
        string[] permissionNames = ["Users.Create", "Users.Update"];
        const string providerName = "Role";
        const string providerKey = "admin";

        var permissions = permissionNames.Select(n => _CreatePermission(n)).ToList();

        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);

        _definitionManager.GetPermissionsAsync(AbortToken).Returns(permissions);
        _grantProviderManager.ValueProviders.Returns([provider]);

        // when
        await _sut.SetAndCommitAsync(
            [.. permissionNames.Select(Permission.FromRuntimeName)],
            providerName,
            providerKey,
            true,
            AbortToken
        );

        // then
        await provider
            .Received(1)
            .SetAsync(
                Arg.Is<IReadOnlyCollection<PermissionDefinition>>(p => p.Count == 2),
                providerKey,
                true,
                AbortToken
            );
    }

    [Fact]
    public async Task should_validate_all_defined_in_batch()
    {
        // given
        string[] permissionNames = ["Users.Create", "NonExistent.Permission"];
        var permission = _CreatePermission("Users.Create");
        var errorDescriptor = new ConflictError("test", "Some permissions undefined");

        _definitionManager.GetPermissionsAsync(AbortToken).Returns([permission]);

        _errorsDescriptor.SomePermissionsAreNotDefined(Arg.Any<IReadOnlyCollection<string>>()).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                [.. permissionNames.Select(Permission.FromRuntimeName)],
                "Role",
                "admin",
                true,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task should_validate_all_enabled_in_batch()
    {
        // given
        string[] permissionNames = ["Users.Create", "Users.Delete"];
        var enabledPermission = _CreatePermission("Users.Create");
        var disabledPermission = _CreatePermission("Users.Delete", isEnabled: false);
        var errorDescriptor = new ConflictError("test", "Some permissions disabled");

        _definitionManager.GetPermissionsAsync(AbortToken).Returns([enabledPermission, disabledPermission]);

        _errorsDescriptor.SomePermissionsAreDisabled(Arg.Any<IReadOnlyCollection<string>>()).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                [.. permissionNames.Select(Permission.FromRuntimeName)],
                "Role",
                "admin",
                true,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ConflictException>();
    }

    #endregion

    #region DeleteAsync

    [Fact]
    public async Task should_delete_all_grants()
    {
        // given
        const string providerName = "Role";
        const string providerKey = "admin";
        _grantStore.DeleteAsync(providerName, providerKey, AbortToken).Returns(["Users.Create", "Users.Delete"]);

        // when
        await _sut.DeleteAndCommitAsync(providerName, providerKey, AbortToken);

        // then
        await _grantStore.Received(1).DeleteAsync(providerName, providerKey, AbortToken);
    }

    [Theory]
    [InlineData("Role ", "admin")]
    [InlineData("Role", "admin ")]
    [InlineData("Role", " admin")]
    public async Task should_refuse_delete_when_key_has_surrounding_white_space(string providerName, string providerKey)
    {
        // when
        var action = () => _sut.DeleteAndCommitAsync(providerName, providerKey, AbortToken);

        // then
        await action.Should().ThrowExactlyAsync<ArgumentException>();
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    #region Change signal

    [Fact]
    public async Task should_publish_the_changed_permission_name_and_scope_after_a_write()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "Role";
        const string providerKey = "admin";
        var permission = _CreatePermission(permissionName);
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider]);

        // when
        await _sut.SetAndCommitAsync(
            Permission.FromRuntimeName(permissionName),
            providerName,
            providerKey,
            true,
            AbortToken
        );

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m =>
                    m.PermissionNames.Count == 1
                    && m.PermissionNames[0] == permissionName
                    && m.ProviderName == providerName
                    && m.ProviderKey == providerKey
                    && m.OriginHostName == "prod/orders-7d"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_publish_every_permission_written_by_a_batch()
    {
        // given
        string[] permissionNames = ["Users.Create", "Users.Update"];
        const string providerName = "Role";
        const string providerKey = "admin";
        var permissions = permissionNames.Select(n => _CreatePermission(n)).ToList();
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);

        _definitionManager.GetPermissionsAsync(AbortToken).Returns(permissions);
        _grantProviderManager.ValueProviders.Returns([provider]);

        // when
        await _sut.SetAndCommitAsync(
            [.. permissionNames.Select(Permission.FromRuntimeName)],
            providerName,
            providerKey,
            true,
            AbortToken
        );

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m =>
                    m.PermissionNames.Count == 2
                    && m.PermissionNames.Contains("Users.Create")
                    && m.PermissionNames.Contains("Users.Update")
                    && m.ProviderName == providerName
                    && m.ProviderKey == providerKey
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_publish_when_a_batch_fails_validation()
    {
        // given
        string[] permissionNames = ["Users.Create", "NonExistent.Permission"];
        var permission = _CreatePermission("Users.Create");
        var errorDescriptor = new ConflictError("test", "Some permissions undefined");

        _definitionManager.GetPermissionsAsync(AbortToken).Returns([permission]);
        _errorsDescriptor.SomePermissionsAreNotDefined(Arg.Any<IReadOnlyCollection<string>>()).Returns(errorDescriptor);

        // when
        var act = () =>
            _sut.SetAndCommitAsync(
                [.. permissionNames.Select(Permission.FromRuntimeName)],
                "Role",
                "admin",
                true,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ConflictException>();
        await _bus.DidNotReceive()
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Any<PermissionGrantChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_publish_every_removed_permission_name_when_a_provider_scope_is_deleted()
    {
        // given
        const string providerName = "Role";
        const string providerKey = "admin";
        _grantStore.DeleteAsync(providerName, providerKey, AbortToken).Returns(["Users.Create", "Users.Delete"]);

        // when
        await _sut.DeleteAndCommitAsync(providerName, providerKey, AbortToken);

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m =>
                    m.PermissionNames.Count == 2
                    && m.PermissionNames.Contains("Users.Create")
                    && m.PermissionNames.Contains("Users.Delete")
                    && m.ProviderName == providerName
                    && m.ProviderKey == providerKey
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_publish_when_a_delete_removed_nothing()
    {
        // given
        _grantStore.DeleteAsync("Role", "admin", AbortToken).Returns([]);

        // when
        await _sut.DeleteAndCommitAsync("Role", "admin", AbortToken);

        // then
        await _bus.DidNotReceive()
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Any<PermissionGrantChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_write_successfully_when_no_bus_is_registered()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "Role";
        var permission = _CreatePermission(permissionName);
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider]);

        var busless = new PermissionManager(
            _definitionManager,
            _grantProviderManager,
            _grantStore,
            _errorsDescriptor,
            _hostIdentity,
            _currentTenant,
            bus: null
        );

        // when
        var act = async () =>
            await busless.SetAndCommitAsync(
                Permission.FromRuntimeName(permissionName),
                providerName,
                "admin",
                true,
                AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        await provider.Received(1).SetAsync(permission, "admin", true, AbortToken);
    }

    [Fact]
    public async Task should_keep_the_write_when_the_announcement_fails()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "Role";
        var permission = _CreatePermission(permissionName);
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);

        _definitionManager.FindAsync(permissionName, AbortToken).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider]);
        _bus.PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Any<PermissionGrantChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("broker down"));

        // when
        var act = async () =>
            await _sut.SetAndCommitAsync(
                Permission.FromRuntimeName(permissionName),
                providerName,
                "admin",
                true,
                AbortToken
            );

        // then
        await act.Should().NotThrowAsync();
        await provider.Received(1).SetAsync(permission, "admin", true, AbortToken);
    }

    [Fact]
    public async Task should_complete_a_committed_save_when_the_caller_cancels_during_the_announcement()
    {
        // given
        const string permissionName = "Users.Create";
        const string providerName = "Role";
        var permission = _CreatePermission(permissionName);
        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(providerName);
        _definitionManager.FindAsync(permissionName, Arg.Any<CancellationToken>()).Returns(permission);
        _grantProviderManager.ValueProviders.Returns([provider]);

        using var cts = new CancellationTokenSource();
        _bus.PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Any<PermissionGrantChangedMessage>(),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<PublishReceipt>>(async _ =>
            {
                await cts.CancelAsync();
                throw new OperationCanceledException(cts.Token);
            });

        // when
        var act = async () =>
            await _sut.SetAndCommitAsync(
                Permission.FromRuntimeName(permissionName),
                providerName,
                "admin",
                true,
                cts.Token
            );

        // then the write is durable, so the announcement runs on its own token and its failure is only logged
        await act.Should().NotThrowAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Any<PermissionGrantChangedMessage>(),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
    }

    #endregion

    #region Helpers

    private void _Define(params PermissionDefinition[] permissions)
    {
        _definitionManager.GetPermissionsAsync(AbortToken).Returns(permissions);

        foreach (var permission in permissions)
        {
            _definitionManager.FindAsync(permission.Name, AbortToken).Returns(permission);
        }
    }

    /// <summary>A provider that answers with every given status, whatever it was asked.</summary>
    private static IPermissionGrantProvider _Provider(
        ICurrentUser currentUser,
        string name,
        params (string Permission, PermissionGrantResult Result)[] statuses
    )
    {
        var answer = new MultiplePermissionGrantStatusResult();

        foreach (var (permission, status) in statuses)
        {
            answer.Add(permission, status);
        }

        var provider = Substitute.For<IPermissionGrantProvider>();
        provider.Name.Returns(name);
        provider
            .CheckAsync(Arg.Any<IReadOnlyCollection<PermissionDefinition>>(), currentUser, Arg.Any<CancellationToken>())
            .Returns(answer);

        return provider;
    }

    private static PermissionGrantResult _Granted(string key) => PermissionGrantResult.Granted([key]);

    private static PermissionGrantResult _Prohibited(string key) => PermissionGrantResult.Prohibited([key]);

    private static PermissionDefinition _CreatePermission(string name, bool isEnabled = true)
    {
        // PermissionDefinition has internal constructor, so use reflection
        var ctor = typeof(PermissionDefinition).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            [typeof(string), typeof(string), typeof(bool)],
            null
        );

        return (PermissionDefinition)ctor!.Invoke([name, name, isEnabled]);
    }

    #endregion
}
