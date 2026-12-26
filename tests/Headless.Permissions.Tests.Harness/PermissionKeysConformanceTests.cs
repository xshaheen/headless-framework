// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// What a typed key writes to and reads from the store, on every permissions storage: the row's name, the answer of a
/// denial, and the answer for a permission nobody defined. A storage binds it by building a host.
/// </summary>
public abstract class PermissionKeysConformanceTests : TestBase
{
    private const string _Role = PermissionGrantProviderNames.Role;

    // Names a normalizer would change: mixed case, a dot, a dash, an underscore, a colon, and a letter outside ASCII.
    private static readonly Permission _Edit = new("Orders.Edit-Ü_v2:Main");
    private static readonly Permission _View = new("orders.view");
    private static readonly Permission _Undefined = new("Orders.NobodyDefinedThis");

    private static readonly TestCurrentUser _UserOfBothRoles = new()
    {
        IsAuthenticated = true,
        UserId = new UserId("u1"),
        WritableRoles = { "editors", "blocked" },
    };

    /// <summary>
    /// Builds a host over an empty permissions store that is ready for reads and writes, with
    /// <paramref name="configureServices"/> applied last.
    /// </summary>
    protected abstract Task<IHost> CreateHostAsync(Action<IServiceCollection> configureServices);

    [Fact]
    public async Task should_store_a_grant_under_the_exact_name_of_its_key()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPermissionManager>();

        // when
        await manager.GrantToRoleAndCommitAsync(_Edit, "editors", AbortToken);
        await manager.RevokeFromRoleAndCommitAsync(_View, "editors", AbortToken);

        // then
        (await _RowsAsync(scope, "editors"))
            .Should()
            .BeEquivalentTo([("Orders.Edit-Ü_v2:Main", true), ("orders.view", false)]);
    }

    [Fact]
    public async Task should_reach_the_same_grant_through_a_key_a_run_time_name_and_a_plain_name()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPermissionManager>();
        var runtimeKey = Permission.FromRuntimeName("Orders.Edit-Ü_v2:Main");

        // when each way of naming the permission writes over the one before it
        await manager.GrantToRoleAndCommitAsync(_Edit, "editors", AbortToken);
        var throughRuntimeName = await manager.IsGrantedAsync(_UserOfBothRoles, runtimeKey, AbortToken);
        await manager.RevokeFromRoleAndCommitAsync(runtimeKey, "editors", AbortToken);
        var throughKey = await manager.IsGrantedAsync(_UserOfBothRoles, _Edit, AbortToken);
        var read = await manager.GetVersionedAsync([_Edit], _Role, "editors", AbortToken);
        await manager.SetVersionedAndCommitAsync(
            new Dictionary<string, bool?>(StringComparer.Ordinal) { ["Orders.Edit-Ü_v2:Main"] = true },
            _Role,
            "editors",
            read.Version,
            AbortToken
        );
        var afterPlainName = await manager.IsGrantedAsync(_UserOfBothRoles, _Edit, AbortToken);

        // then
        throughRuntimeName.Should().BeTrue();
        throughKey.Should().BeFalse();
        afterPlainName.Should().BeTrue();
        (await _RowsAsync(scope, "editors")).Should().Equal(("Orders.Edit-Ü_v2:Main", true));
    }

    [Fact]
    public async Task should_let_a_prohibition_win_over_a_grant()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPermissionManager>();
        await manager.GrantToRoleAndCommitAsync(_Edit, "editors", AbortToken);
        var before = await manager.IsGrantedAsync(_UserOfBothRoles, _Edit, AbortToken);

        // when
        await manager.RevokeFromRoleAndCommitAsync(_Edit, "blocked", AbortToken);

        // then
        before.Should().BeTrue();
        (await manager.IsGrantedAsync(_UserOfBothRoles, _Edit, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_deny_a_permission_nobody_defined_even_when_a_grant_is_stored()
    {
        // given a grant left from a permission that no longer exists
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IPermissionManager>();
        await scope
            .ServiceProvider.GetRequiredService<IPermissionGrantRepository>()
            .InsertAsync(
                new PermissionGrantRecord(Guid.NewGuid(), _Undefined.Name, _Role, "editors", isGranted: true),
                AbortToken
            );

        // when
        var granted = await manager.IsGrantedAsync(_UserOfBothRoles, _Undefined, AbortToken);
        var write = () => manager.GrantToRoleAndCommitAsync(_Undefined, "editors", AbortToken);

        // then
        granted.Should().BeFalse();
        await write.Should().ThrowAsync<ConflictException>();
    }

    private Task<IHost> _CreateHostAsync()
    {
        return CreateHostAsync(services => services.AddPermissionDefinitionProvider<KeysDefinitionProvider>());
    }

    private static async Task<IEnumerable<(string Name, bool IsGranted)>> _RowsAsync(
        AsyncServiceScope scope,
        string role
    )
    {
        var rows = await scope
            .ServiceProvider.GetRequiredService<IPermissionGrantRepository>()
            .GetListAsync(_Role, role, AbortToken);

        return rows.Select(x => (x.Name, x.IsGranted));
    }

    [UsedImplicitly]
    private sealed class KeysDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context)
        {
            var group = context.AddGroup("Orders");
            group.AddChild(_Edit);
            group.AddChild(_View);
        }
    }
}
