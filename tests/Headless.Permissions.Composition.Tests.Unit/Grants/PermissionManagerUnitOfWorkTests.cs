// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Context;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Grants;

public sealed class PermissionManagerUnitOfWorkTests : TestBase
{
    private const string _ProviderName = "Role";
    private const string _ProviderKey = "admin";

    private readonly IPermissionDefinitionManager _definitionManager = Substitute.For<IPermissionDefinitionManager>();

    private readonly IPermissionGrantProviderManager _grantProviderManager =
        Substitute.For<IPermissionGrantProviderManager>();

    private readonly IPermissionGrantStore _grantStore = Substitute.For<IPermissionGrantStore>();
    private readonly IPermissionErrorsDescriptor _errorsDescriptor = Substitute.For<IPermissionErrorsDescriptor>();
    private readonly ICurrentTenant _currentTenant = Substitute.For<ICurrentTenant>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly IEnlistablePermissionGrantProvider _provider =
        Substitute.For<IEnlistablePermissionGrantProvider>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly List<Func<ValueTask>> _afterCommit = [];
    private readonly PermissionManager _sut;

    public PermissionManagerUnitOfWorkTests()
    {
        var hostIdentity = Substitute.For<IHostIdentityAccessor>();
        hostIdentity.HostName.Returns("prod/orders-7d");
        _provider.Name.Returns(_ProviderName);
        _grantProviderManager.ValueProviders.Returns([_provider]);
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());

        _sut = new PermissionManager(
            _definitionManager,
            _grantProviderManager,
            _grantStore,
            _errorsDescriptor,
            hostIdentity,
            _currentTenant,
            _bus
        );
    }

    [Fact]
    public async Task should_write_through_the_provider_enlisted_path_and_announce_only_after_commit()
    {
        // given
        var permission = _CreatePermission("Users.Create");
        _definitionManager.FindAsync("Users.Create", AbortToken).Returns(permission);

        // when
        await _sut.SetAsync(
            _unit,
            Permission.FromRuntimeName("Users.Create"),
            _ProviderName,
            _ProviderKey,
            isGranted: true,
            AbortToken
        );

        // then the write enlisted and nothing was announced yet
        await _provider
            .Received(1)
            .SetEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<PermissionDefinition>>(x => x.Single() == permission),
                _ProviderKey,
                true,
                AbortToken
            );
        await _provider
            .DidNotReceiveWithAnyArgs()
            .SetAsync(default(PermissionDefinition)!, default!, default, AbortToken);
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(PermissionTopics.GrantChanged, default, null, AbortToken);

        // and the announcement goes out when the unit commits
        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m =>
                    m.PermissionNames.Single() == "Users.Create"
                    && m.ProviderName == _ProviderName
                    && m.ProviderKey == _ProviderKey
                    && m.OriginHostName == "prod/orders-7d"
                ),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_save_a_versioned_group_through_the_unit_and_announce_only_after_commit()
    {
        // given
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission("Users.Create")]);
        _provider
            .SetVersionedEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>>>(x => x.Single().Value == false),
                _ProviderKey,
                "v1",
                AbortToken
            )
            .Returns("v2");

        // when
        var version = await _sut.SetVersionedAsync(
            _unit,
            _States(isGranted: false),
            _ProviderName,
            _ProviderKey,
            "v1",
            AbortToken
        );

        // then
        version.Should().Be("v2");
        await _provider
            .DidNotReceiveWithAnyArgs()
            .SetVersionedAsync(default!, default!, default!, cancellationToken: AbortToken);
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(PermissionTopics.GrantChanged, default, null, AbortToken);
        await _CommitAsync();
        await _bus.ReceivedWithAnyArgs(1).PublishAsync(PermissionTopics.GrantChanged, default, null, AbortToken);
    }

    [Fact]
    public async Task should_reject_a_stale_versioned_save_in_a_unit_and_register_no_announcement()
    {
        // given
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission("Users.Create")]);
        _errorsDescriptor
            .VersionMismatch(_ProviderName)
            .Returns(new DefaultPermissionErrorsDescriptor().VersionMismatch(_ProviderName));
        _provider
            .SetVersionedEnlistedAsync(default!, default!, default!, default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<string>(new DBConcurrencyException("changed")));

        // when
        var act = () =>
            _sut.SetVersionedAsync(_unit, _States(isGranted: true), _ProviderName, _ProviderKey, "stale", AbortToken);

        // then
        (await act.Should().ThrowExactlyAsync<VersionMismatchException>())
            .Which.Error.Code.Should()
            .Be("g:permission_version_mismatch");
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_without_names_or_a_version()
    {
        // when
        var noNames = () =>
            _sut.SetVersionedAsync(
                _unit,
                new Dictionary<string, bool?>(StringComparer.Ordinal),
                _ProviderName,
                _ProviderKey,
                "v1",
                AbortToken
            );
        var noVersion = () =>
            _sut.SetVersionedAsync(_unit, _States(isGranted: true), _ProviderName, _ProviderKey, " ", AbortToken);

        // then
        await noNames.Should().ThrowAsync<ArgumentException>();
        await noVersion.Should().ThrowAsync<ArgumentException>();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_announce_a_batch_under_the_tenant_that_wrote_it()
    {
        // given
        string[] names = ["Users.Create", "Users.Update"];
        _definitionManager.GetPermissionsAsync(AbortToken).Returns(names.Select(n => _CreatePermission(n)).ToList());
        _currentTenant.Id.Returns("tenant-a");
        _currentTenant.Name.Returns("Tenant A");

        // when the write ran in tenant-a, and the unit completes after the code left it
        await _sut.SetAsync(
            _unit,
            [.. names.Select(Permission.FromRuntimeName)],
            _ProviderName,
            _ProviderKey,
            isGranted: false,
            AbortToken
        );
        _currentTenant.Id.Returns((string?)null);
        await _CommitAsync();

        // then
        _currentTenant.Received(1).Change("tenant-a", "Tenant A");
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Count == 2),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_delete_through_the_provider_enlisted_path_and_announce_after_commit()
    {
        // given
        _provider.DeleteAllEnlistedAsync(_unit, _ProviderKey, AbortToken).Returns(["Users.Create", "Users.Delete"]);

        // when
        await _sut.DeleteAsync(_unit, _ProviderName, _ProviderKey, AbortToken);

        // then
        _grantStore.ReceivedCalls().Should().BeEmpty();
        await _bus.DidNotReceiveWithAnyArgs().PublishAsync(PermissionTopics.GrantChanged, default, null, AbortToken);
        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Count == 2),
                Arg.Is<PublishOptions>(static options => options.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_delete_many_targets_through_the_provider_enlisted_path(bool byPrefix)
    {
        // given
        var removed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["admin"] = ["Users.Create"],
            ["auditor"] = ["Users.Read"],
        };
        string[] keys = ["admin", "auditor"];
        _provider.DeleteAllEnlistedAsync(_unit, keys, AbortToken).Returns(removed);
        _provider.DeleteByProviderKeyPrefixEnlistedAsync(_unit, "a", AbortToken).Returns(removed);

        // when
        await (
            byPrefix
                ? _sut.DeleteByProviderKeyPrefixAsync(_unit, _ProviderName, "a", AbortToken)
                : _sut.DeleteAsync(_unit, _ProviderName, keys, AbortToken)
        );

        // then each target is announced, and only after the commit
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.ProviderKey == "admin"),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.ProviderKey == "auditor"),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_refuse_an_invalid_enlisted_removal_before_it_reaches_the_provider()
    {
        // given
        Func<Task>[] removals =
        [
            () => _sut.UnsetAsync(_unit, [], _ProviderName, _ProviderKey, AbortToken),
            () => _sut.UnsetAsync(_unit, (Permission)null!, _ProviderName, _ProviderKey, AbortToken),
            () => _sut.UnsetAsync(_unit, [null!], _ProviderName, _ProviderKey, AbortToken),
            () => _sut.UnsetAsync(_unit, Permission.FromRuntimeName("Users.Create"), _ProviderName, "", AbortToken),
            () => _sut.DeleteAsync(_unit, _ProviderName, (string)null!, AbortToken),
            () => _sut.DeleteAsync(_unit, _ProviderName, "admin ", AbortToken),
            () => _sut.DeleteAsync(_unit, null!, _ProviderKey, AbortToken),
        ];

        // when & then
        foreach (var removal in removals)
        {
            await removal.Should().ThrowAsync<ArgumentException>();
        }

        _provider.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_register_no_announcement_when_an_enlisted_delete_removed_nothing()
    {
        // given
        _provider.DeleteAllEnlistedAsync(_unit, _ProviderKey, AbortToken).Returns([]);

        // when
        await _sut.DeleteAsync(_unit, _ProviderName, _ProviderKey, AbortToken);

        // then
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_an_undefined_permission_before_writing_or_registering_work()
    {
        // given
        _definitionManager.FindAsync("Missing", AbortToken).Returns((PermissionDefinition?)null);
        _errorsDescriptor.PermissionIsNotDefined("Missing").Returns(new ConflictError("g:missing", "missing"));

        // when
        var act = () =>
            _sut.SetAsync(
                _unit,
                Permission.FromRuntimeName("Missing"),
                _ProviderName,
                _ProviderKey,
                isGranted: true,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ConflictException>();
        _provider
            .ReceivedCalls()
            .Should()
            .NotContain(c => !string.Equals(c.GetMethodInfo().Name, "get_Name", StringComparison.Ordinal));
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_null_unit()
    {
        // when
        var act = () =>
            _sut.SetAsync(
                null!,
                Permission.FromRuntimeName("Users.Create"),
                _ProviderName,
                _ProviderKey,
                isGranted: true,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_refuse_a_provider_that_cannot_enlist()
    {
        // given a provider that implements only the autonomous members
        var permission = _CreatePermission("Users.Create");
        _definitionManager.FindAsync("Users.Create", AbortToken).Returns(permission);
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([permission]);
        _grantProviderManager.ValueProviders.Returns([new AutonomousOnlyProvider()]);

        // when
        var act = () =>
            _sut.SetAsync(
                _unit,
                Permission.FromRuntimeName("Users.Create"),
                "Custom",
                _ProviderKey,
                isGranted: true,
                AbortToken
            );

        // then
        await act.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("*'Custom'*IEnlistablePermissionGrantProvider*");

        Func<Task>[] removals =
        [
            async () =>
                await _sut.SetVersionedAsync(_unit, _States(isGranted: true), "Custom", _ProviderKey, "v1", AbortToken),
            () =>
                _sut.UnsetAsync(_unit, Permission.FromRuntimeName("Users.Create"), "Custom", _ProviderKey, AbortToken),
            () => _sut.DeleteAsync(_unit, "Custom", _ProviderKey, AbortToken),
            () => _sut.DeleteAsync(_unit, "Custom", [_ProviderKey], AbortToken),
            () => _sut.DeleteByProviderKeyPrefixAsync(_unit, "Custom", "ad", AbortToken),
        ];

        foreach (var removal in removals)
        {
            await removal
                .Should()
                .ThrowAsync<NotSupportedException>()
                .WithMessage("*'Custom'*IEnlistablePermissionGrantProvider*");
        }

        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_unset_autonomously_and_inside_a_unit_announcing_only_removed_names()
    {
        // given
        var create = _CreatePermission("Users.Create");
        var delete = _CreatePermission("Users.Delete");
        _definitionManager.FindAsync("Users.Create", AbortToken).Returns(create);
        _definitionManager.FindAsync("Users.Delete", AbortToken).Returns(delete);
        _provider
            .UnsetAsync(
                Arg.Is<IReadOnlyCollection<string>>(names => names.Single() == "Users.Create"),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Create"]);
        _provider
            .UnsetEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(names => names.Single() == "Users.Delete"),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Delete"]);

        // when — autonomous unset publishes immediately
        await _sut.UnsetAndCommitAsync(
            Permission.FromRuntimeName("Users.Create"),
            _ProviderName,
            _ProviderKey,
            AbortToken
        );

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Single() == "Users.Create"),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );

        // when — enlisted unset defers publication until commit
        await _sut.UnsetAsync(
            _unit,
            Permission.FromRuntimeName("Users.Delete"),
            _ProviderName,
            _ProviderKey,
            AbortToken
        );
        await _bus.DidNotReceive()
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Single() == "Users.Delete"),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );

        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Single() == "Users.Delete"),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_unset_a_batch_autonomously_and_inside_a_unit_announcing_only_removed_names()
    {
        // given two defined names, of which the store holds a record only for the first
        string[] names = ["Users.Create", "Users.Read"];
        _definitionManager.GetPermissionsAsync(AbortToken).Returns(names.Select(n => _CreatePermission(n)).ToList());
        _provider
            .UnsetAsync(
                Arg.Is<IReadOnlyCollection<string>>(x => x.Order(StringComparer.Ordinal).SequenceEqual(names)),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Create"]);
        _provider
            .UnsetEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(x => x.Order(StringComparer.Ordinal).SequenceEqual(names)),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Read"]);

        // when the autonomous batch runs, it announces only the removed name, immediately
        await _sut.UnsetAndCommitAsync(
            [.. names.Select(Permission.FromRuntimeName)],
            _ProviderName,
            _ProviderKey,
            AbortToken
        );

        // then
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.SequenceEqual(new[] { "Users.Create" })),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );

        // when the enlisted batch runs, it announces only after the commit
        await _sut.UnsetAsync(
            _unit,
            [.. names.Select(Permission.FromRuntimeName)],
            _ProviderName,
            _ProviderKey,
            AbortToken
        );
        await _bus.DidNotReceive()
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.SequenceEqual(new[] { "Users.Read" })),
                Arg.Any<PublishOptions>(),
                Arg.Any<CancellationToken>()
            );

        await _CommitAsync();
        await _bus.Received(1)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.SequenceEqual(new[] { "Users.Read" })),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_unset_a_retired_permission_autonomously_and_inside_a_unit()
    {
        // given a name the application no longer defines, still holding a stored grant
        _definitionManager.FindAsync("Users.Retired", AbortToken).Returns((PermissionDefinition?)null);
        _provider
            .UnsetAsync(
                Arg.Is<IReadOnlyCollection<string>>(names => names.Single() == "Users.Retired"),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Retired"]);
        _provider
            .UnsetEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(names => names.Single() == "Users.Retired"),
                _ProviderKey,
                AbortToken
            )
            .Returns(["Users.Retired"]);

        // when
        await _sut.UnsetAndCommitAsync(
            Permission.FromRuntimeName("Users.Retired"),
            _ProviderName,
            _ProviderKey,
            AbortToken
        );
        await _sut.UnsetAsync(
            _unit,
            Permission.FromRuntimeName("Users.Retired"),
            _ProviderName,
            _ProviderKey,
            AbortToken
        );
        await _CommitAsync();

        // then both paths reached the provider and announced the removal
        await _provider.Received(1).UnsetAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderKey, AbortToken);
        await _provider
            .Received(1)
            .UnsetEnlistedAsync(_unit, Arg.Any<IReadOnlyCollection<string>>(), _ProviderKey, AbortToken);
        await _bus.Received(2)
            .PublishAsync(
                PermissionTopics.GrantChanged,
                Arg.Is<PermissionGrantChangedMessage>(m => m.PermissionNames.Single() == "Users.Retired"),
                Arg.Is<PublishOptions>(static o => o.IsSystemMessage),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_unset_a_batch_mixing_defined_and_retired_names()
    {
        // given one defined name and one the application retired
        string[] names = ["Users.Create", "Users.Retired"];
        _definitionManager.GetPermissionsAsync(AbortToken).Returns([_CreatePermission("Users.Create")]);
        _provider
            .UnsetAsync(Arg.Any<IReadOnlyCollection<string>>(), _ProviderKey, AbortToken)
            .Returns(["Users.Retired"]);
        _provider
            .UnsetEnlistedAsync(_unit, Arg.Any<IReadOnlyCollection<string>>(), _ProviderKey, AbortToken)
            .Returns(["Users.Retired"]);

        // when
        await _sut.UnsetAndCommitAsync(
            [.. names.Select(Permission.FromRuntimeName)],
            _ProviderName,
            _ProviderKey,
            AbortToken
        );
        await _sut.UnsetAsync(
            _unit,
            [.. names.Select(Permission.FromRuntimeName)],
            _ProviderName,
            _ProviderKey,
            AbortToken
        );

        // then the provider was asked to remove both names on each path
        await _provider
            .Received(1)
            .UnsetAsync(
                Arg.Is<IReadOnlyCollection<string>>(x => x.Order(StringComparer.Ordinal).SequenceEqual(names)),
                _ProviderKey,
                AbortToken
            );
        await _provider
            .Received(1)
            .UnsetEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<string>>(x => x.Order(StringComparer.Ordinal).SequenceEqual(names)),
                _ProviderKey,
                AbortToken
            );
    }

    [Fact]
    public async Task should_refuse_to_unset_a_retired_permission_for_an_unregistered_provider()
    {
        // given
        _definitionManager.FindAsync("Users.Retired", AbortToken).Returns((PermissionDefinition?)null);
        _errorsDescriptor
            .PermissionsProviderNotFound("Missing")
            .Returns(new ConflictError("g:provider_missing", "missing"));

        // when
        var autonomous = () =>
            _sut.UnsetAndCommitAsync(Permission.FromRuntimeName("Users.Retired"), "Missing", _ProviderKey, AbortToken);
        var enlisted = () =>
            _sut.UnsetAsync(_unit, Permission.FromRuntimeName("Users.Retired"), "Missing", _ProviderKey, AbortToken);

        // then
        await autonomous.Should().ThrowAsync<ConflictException>();
        await enlisted.Should().ThrowAsync<ConflictException>();
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_still_refuse_to_unset_a_defined_but_disabled_permission()
    {
        // given
        var disabled = _CreatePermission("Users.Create", isEnabled: false);
        _definitionManager.FindAsync("Users.Create", AbortToken).Returns(disabled);
        _errorsDescriptor
            .PermissionDisabled("Users.Create")
            .Returns(new ConflictError("g:permission_disabled", "disabled"));

        // when
        var act = () =>
            _sut.UnsetAndCommitAsync(
                Permission.FromRuntimeName("Users.Create"),
                _ProviderName,
                _ProviderKey,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ConflictException>();
        _grantStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_skip_provider_store_and_announcement_when_enlisted_delete_receives_empty_provider_keys()
    {
        // when — empty batch for both a registered enlistable provider and an unregistered provider
        await _sut.DeleteAsync(_unit, _ProviderName, [], AbortToken);
        await _sut.DeleteAsync(_unit, "RetiredProvider", [], AbortToken);

        // then
        _provider.ReceivedCalls().Should().BeEmpty();
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_throw_for_non_enlistable_provider_when_enlisted_delete_receives_empty_provider_keys()
    {
        // given — a provider that cannot join a unit of work
        var nonEnlistable = new AutonomousOnlyProvider();
        _grantProviderManager.ValueProviders.Returns([_provider, nonEnlistable]);

        // when
        var act = () => _sut.DeleteAsync(_unit, nonEnlistable.Name, [], AbortToken);

        // then
        await act.Should().NotThrowAsync();
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
        _bus.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_completed_unit_when_enlisted_delete_receives_empty_provider_keys()
    {
        // given
        _unit.State.Returns(UnitOfWorkState.Completed);

        // when
        var act = () => _sut.DeleteAsync(_unit, _ProviderName, [], AbortToken);

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        _provider.ReceivedCalls().Should().BeEmpty();
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_non_enlistable_provider_with_not_supported_for_non_empty_keys_even_when_unit_completed()
    {
        // given — a provider that cannot join a unit of work and a completed unit
        var nonEnlistable = new AutonomousOnlyProvider();
        _grantProviderManager.ValueProviders.Returns([_provider, nonEnlistable]);
        _unit.State.Returns(UnitOfWorkState.Completed);

        // when
        var act = () => _sut.DeleteAsync(_unit, nonEnlistable.Name, [_ProviderKey], AbortToken);

        // then — non-empty batch keeps the provider capability failure rather than preempting it with unit state
        await act.Should()
            .ThrowExactlyAsync<NotSupportedException>()
            .WithMessage("*'Custom'*IEnlistablePermissionGrantProvider*");
        _grantStore.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    private static Dictionary<string, bool?> _States(bool? isGranted)
    {
        return new(StringComparer.Ordinal) { ["Users.Create"] = isGranted };
    }

    private async Task _CommitAsync()
    {
        foreach (var work in _afterCommit)
        {
            await work();
        }
    }

    private static PermissionDefinition _CreatePermission(string name, bool isEnabled = true)
    {
        var ctor = typeof(PermissionDefinition).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null,
            [typeof(string), typeof(string), typeof(bool)],
            null
        );

        return (PermissionDefinition)ctor!.Invoke([name, name, isEnabled]);
    }

    private sealed class AutonomousOnlyProvider : IPermissionGrantProvider
    {
        public string Name => "Custom";

        public Task<PermissionGrantResult> CheckAsync(
            PermissionDefinition permission,
            ICurrentUser currentUser,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<MultiplePermissionGrantStatusResult> CheckAsync(
            IReadOnlyCollection<PermissionDefinition> permissions,
            ICurrentUser currentUser,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task SetAsync(
            PermissionDefinition permission,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task SetAsync(
            IReadOnlyCollection<PermissionDefinition> permissions,
            string providerKey,
            bool isGranted,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> UnsetAsync(
            IReadOnlyCollection<string> permissionNames,
            string providerKey,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> DeleteAllAsync(string providerKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
            IReadOnlyCollection<string> providerKeys,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
            string providerKeyPrefix,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
