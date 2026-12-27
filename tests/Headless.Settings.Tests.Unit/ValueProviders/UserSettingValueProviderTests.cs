// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Primitives;
using Headless.Settings;
using Headless.Testing.Tests;

namespace Tests.ValueProviders;

public sealed class UserSettingValueProviderTests : TestBase
{
    private readonly ISettingValueStore _store = Substitute.For<ISettingValueStore>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly UserSettingValueProvider _sut;

    public UserSettingValueProviderTests()
    {
        _sut = new UserSettingValueProvider(_store, _user);
    }

    [Fact]
    public async Task should_read_from_store_with_user_key()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        var userId = new UserId("user-123");
        _user.UserId.Returns(userId);
        _store
            .GetOrDefaultAsync("user.setting", SettingValueProviderNames.User, userId.ToString(), AbortToken)
            .Returns("user-value");

        // when
        var result = await _sut.GetOrDefaultAsync(setting, cancellationToken: AbortToken);

        // then
        result.Should().Be("user-value");
    }

    [Fact]
    public async Task should_use_current_user_id()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        var userId = new UserId("current-user-id");
        _user.UserId.Returns(userId);

        // when
        await _sut.GetOrDefaultAsync(setting, providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .GetOrDefaultAsync("user.setting", SettingValueProviderNames.User, userId.ToString(), AbortToken);
    }

    [Fact]
    public async Task should_use_provided_key_over_current()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        var userId = new UserId("current-user-id");
        _user.UserId.Returns(userId);

        // when
        await _sut.GetOrDefaultAsync(setting, providerKey: "explicit-user-id", AbortToken);

        // then
        await _store
            .Received(1)
            .GetOrDefaultAsync("user.setting", SettingValueProviderNames.User, "explicit-user-id", AbortToken);
    }

    [Fact]
    public async Task should_return_null_when_no_user()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        _user.UserId.Returns((UserId?)null);

        // when
        var result = await _sut.GetOrDefaultAsync(setting, cancellationToken: AbortToken);
        var all = await _sut.GetAllAsync([setting], cancellationToken: AbortToken);

        // then
        result.Should().BeNull();
        all.Should().ContainSingle().Which.Should().Be(new SettingValue(setting.Name, Value: null));
        await _store.DidNotReceiveWithAnyArgs().GetOrDefaultAsync(default!, default!, default, AbortToken);
        await _store.DidNotReceiveWithAnyArgs().GetAllAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_refuse_writes_clears_and_deletes_without_active_user()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        _user.UserId.Returns((UserId?)null);
        var unit = Substitute.For<Headless.UnitOfWork.IUnitOfWork>();

        Func<Task>[] calls =
        [
            () => _sut.SetAsync(setting, "v", providerKey: null, AbortToken),
            () => _sut.SetAllAsync([new(setting, "v")], providerKey: null, AbortToken),
            () => _sut.ClearAsync(setting, providerKey: null, AbortToken),
            async () => _ = await _sut.DeleteAllAsync(providerKey: null, AbortToken),
            () => _sut.SetAllEnlistedAsync(unit, [new(setting, "v")], providerKey: null, AbortToken),
            async () => _ = await _sut.DeleteAllEnlistedAsync(unit, providerKey: null, AbortToken),
            async () => _ = await _sut.SetAllVersionedAsync([new(setting, "v")], providerKey: null, "v1", AbortToken),
            async () =>
                _ = await _sut.SetAllVersionedEnlistedAsync(
                    unit,
                    [new(setting, "v")],
                    providerKey: null,
                    "v1",
                    AbortToken
                ),
        ];

        // when / then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<InvalidOperationException>().WithMessage("*user*provider key*");
        }

        _store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_write_to_store_with_user_key()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        var userId = new UserId("user-456");
        _user.UserId.Returns(userId);

        // when
        await _sut.SetAsync(setting, "new-user-value", providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .SetAsync("user.setting", "new-user-value", SettingValueProviderNames.User, userId.ToString(), AbortToken);
    }

    [Fact]
    public async Task should_clear_from_store()
    {
        // given
        var setting = new SettingDefinition("user.setting");
        var userId = new UserId("user-789");
        _user.UserId.Returns(userId);

        // when
        await _sut.ClearAsync(setting, providerKey: null, AbortToken);

        // then
        await _store
            .Received(1)
            .DeleteAsync("user.setting", SettingValueProviderNames.User, userId.ToString(), AbortToken);
    }

    [Fact]
    public void should_return_provider_name()
    {
        // when & then
        _sut.Name.Should().Be(SettingValueProviderNames.User);
        UserSettingValueProvider.ProviderName.Should().Be("User");
    }
}
