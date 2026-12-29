// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Caching;
using Headless.Context;
using Headless.MultiTenancy;
using Headless.Permissions;
using Headless.Permissions.Resources;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests.Grants;

/// <summary>A check through the built-in user and role providers over the default store.</summary>
public sealed class PermissionManagerCachedGrantsTests : TestBase
{
    private const string _Read = "Orders.Read";
    private static readonly Permission _ReadKey = new(_Read);
    private const string _Edit = "Orders.Edit";
    private static readonly Permission _EditKey = new(_Edit);
    private const string _User = "user-1";

    private readonly ICache<PermissionGrantCacheItem> _cache = Substitute.For<ICache<PermissionGrantCacheItem>>();
    private readonly IPermissionGrantRepository _repository = Substitute.For<IPermissionGrantRepository>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();

    // What the cache holds, by key; a key that is not here is a miss.
    private readonly Dictionary<string, PermissionGrantCacheItem> _cached = [with(StringComparer.Ordinal)];
    private readonly List<string[]> _cacheReads = [];
    private readonly PermissionManager _sut;

    public PermissionManagerCachedGrantsTests()
    {
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), AbortToken)
            .Returns(call =>
            {
                string[] keys = [.. call.Arg<IEnumerable<string>>()];
                _cacheReads.Add(keys);

                return keys.ToDictionary(
                    key => key,
                    key =>
                        _cached.TryGetValue(key, out var item)
                            ? new CacheValue<PermissionGrantCacheItem>(item, hasValue: true)
                            : CacheValue<PermissionGrantCacheItem>.NoValue,
                    StringComparer.Ordinal
                );
            });
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<string>(), Arg.Any<string>(), AbortToken)
            .Returns([]);

        _currentUser.UserId.Returns(new UserId(_User));
        _currentUser.Roles.Returns(new HashSet<string>(StringComparer.Ordinal) { "editor", "auditor" });

        List<PermissionDefinition> definitions = [new(_Read), new(_Edit)];
        var definitionManager = Substitute.For<IPermissionDefinitionManager>();
        definitionManager.GetPermissionsAsync(AbortToken).Returns(definitions);
        definitionManager
            .FindAsync(Arg.Any<string>(), AbortToken)
            .Returns(call =>
                definitions.Find(x => string.Equals(x.Name, call.Arg<string>(), StringComparison.Ordinal))
            );

        var store = new PermissionGrantStore(
            definitionManager,
            _repository,
            Substitute.For<IGuidGenerator>(),
            _cache,
            Substitute.For<ICurrentTenant>(),
            Options.Create(new PermissionManagementOptions()),
            NullLogger<PermissionGrantStore>.Instance
        );
        var providers = Substitute.For<IPermissionGrantProviderManager>();
        providers.ValueProviders.Returns([
            new RolePermissionGrantProvider(store),
            new UserPermissionGrantProvider(store),
        ]);

        _sut = new PermissionManager(
            definitionManager,
            providers,
            store,
            new DefaultPermissionErrorsDescriptor(),
            Substitute.For<IHostIdentityAccessor>(),
            Substitute.For<ICurrentTenant>()
        );
    }

    [Fact]
    public async Task should_read_the_user_and_every_role_in_one_cache_call_when_all_are_cached()
    {
        // given
        _Cache("User", _User, read: true, edit: null);
        _Cache("Role", "editor", read: true, edit: true);
        _Cache("Role", "auditor", read: true, edit: null);

        // when
        var results = await _sut.GetAllAsync([_ReadKey, _EditKey], _currentUser, cancellationToken: AbortToken);

        // then
        _cacheReads.Should().ContainSingle().Which.Should().BeEquivalentTo(_cached.Keys);
        var read = results.Single(x => string.Equals(x.Name, _Read, StringComparison.Ordinal));
        read.IsGranted.Should().BeTrue();
        read.Providers.Should().HaveCount(2);
        read.Providers.Single(x => string.Equals(x.Name, "Role", StringComparison.Ordinal))
            .Keys.Should()
            .Equal("auditor", "editor");
        read.Providers.Single(x => string.Equals(x.Name, "User", StringComparison.Ordinal)).Keys.Should().Equal(_User);
        var edit = results.Single(x => string.Equals(x.Name, _Edit, StringComparison.Ordinal));
        edit.IsGranted.Should().BeTrue();
        edit.Providers.Should().ContainSingle().Which.Keys.Should().Equal("editor");
        _repository.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("User", _User)]
    [InlineData("Role", "auditor")]
    public async Task should_deny_when_any_cached_grant_prohibits(string providerName, string providerKey)
    {
        // given
        _Cache("User", _User, read: true, edit: true);
        _Cache("Role", "editor", read: true, edit: true);
        _Cache("Role", "auditor", read: true, edit: true);
        _Cache(providerName, providerKey, read: false, edit: true);

        // when
        var results = await _sut.GetAllAsync([_ReadKey, _EditKey], _currentUser, cancellationToken: AbortToken);

        // then
        _cacheReads.Should().ContainSingle();
        results.Single(x => string.Equals(x.Name, _Read, StringComparison.Ordinal)).IsGranted.Should().BeFalse();
        results.Single(x => string.Equals(x.Name, _Edit, StringComparison.Ordinal)).IsGranted.Should().BeTrue();
    }

    [Fact]
    public async Task should_load_only_the_providers_the_cache_cannot_answer()
    {
        // given the roles are cached and one of the user's two entries is not
        _Cache("Role", "editor", read: null, edit: null);
        _Cache("Role", "auditor", read: null, edit: null);
        _Cache("User", _User, read: true, edit: null);
        var missingKey = PermissionGrantCacheItem.CalculateCacheKey(_Edit, "User", _User);
        _cached.Remove(missingKey);
        _repository
            .GetListAsync(Arg.Any<IReadOnlyCollection<string>>(), "User", _User, AbortToken)
            .Returns([
                new PermissionGrantRecord(Guid.NewGuid(), _Edit, "User", _User, isGranted: true, tenantId: null),
            ]);

        // when
        var results = await _sut.GetAllAsync([_ReadKey, _EditKey], _currentUser, cancellationToken: AbortToken);

        // then
        results.Should().OnlyContain(x => x.IsGranted);
        _cacheReads[0]
            .Should()
            .BeEquivalentTo([.. _cached.Keys, missingKey], "one read asks for every provider before any of them loads");
        _cacheReads
            .Skip(1)
            .SelectMany(x => x)
            .Should()
            .OnlyContain(key => key.Contains("User", StringComparison.Ordinal));
        _repository.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_read_for_the_roles_when_the_user_has_none()
    {
        // given
        _currentUser.Roles.Returns(new HashSet<string>(StringComparer.Ordinal));
        _Cache("User", _User, read: true, edit: false);

        // when
        var results = await _sut.GetAllAsync([_ReadKey, _EditKey], _currentUser, cancellationToken: AbortToken);

        // then
        _cacheReads.Should().ContainSingle().Which.Should().HaveCount(2);
        results.Single(x => string.Equals(x.Name, _Read, StringComparison.Ordinal)).IsGranted.Should().BeTrue();
        results.Single(x => string.Equals(x.Name, _Edit, StringComparison.Ordinal)).IsGranted.Should().BeFalse();
    }

    private void _Cache(string providerName, string providerKey, bool? read, bool? edit)
    {
        _cached[PermissionGrantCacheItem.CalculateCacheKey(_Read, providerName, providerKey)] = new(read);
        _cached[PermissionGrantCacheItem.CalculateCacheKey(_Edit, providerName, providerKey)] = new(edit);
    }
}
