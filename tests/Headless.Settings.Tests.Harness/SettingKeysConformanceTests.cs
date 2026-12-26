// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// What a typed key writes to and reads from the store, on every settings storage: the row's name and text, what a row
/// written as plain text reads as, and the levels a setting accepts. A storage binds it by building a host.
/// </summary>
public abstract class SettingKeysConformanceTests : TestBase
{
    private const string _Tenant = SettingValueProviderNames.Tenant;
    private const string _User = SettingValueProviderNames.User;

    // Names a normalizer would change: mixed case, a dot, a dash, an underscore, a colon, and a letter outside ASCII.
    private static readonly Setting<string?> _Text = new("Billing.Notes-Ü_v2:Main", SettingScope.User);
    private static readonly Setting<int> _Days = new("Billing.GracePeriodDays", SettingScope.Tenant);
    private static readonly Setting<bool> _Enabled = new("Billing.isEnabled", SettingScope.User);
    private static readonly Setting<string> _PlatformUrl = new("Platform.Url", SettingScope.Global);

    /// <summary>
    /// Builds a host over an empty settings store that is ready for reads and writes, with
    /// <paramref name="configureServices"/> applied last.
    /// </summary>
    protected abstract Task<IHost> CreateHostAsync(Action<IServiceCollection> configureServices);

    [Fact]
    public async Task should_store_a_value_under_the_exact_name_and_text_of_its_key()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        await manager.SetForTenantAndCommitAsync(_Text, "plain \"text\"", "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(_Days, 30, "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(_Enabled, true, "t1", cancellationToken: AbortToken);

        // then a string is stored as it is, and every other type as JSON
        (await _RowsAsync(scope, _Tenant, "t1"))
            .Should()
            .BeEquivalentTo([
                ("Billing.Notes-Ü_v2:Main", "plain \"text\""),
                ("Billing.GracePeriodDays", "30"),
                ("Billing.isEnabled", "true"),
            ]);
    }

    [Fact]
    public async Task should_reach_the_same_row_through_a_key_a_run_time_name_and_a_plain_name()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        var runtimeKey = Setting.FromRuntimeName<int>("Billing.GracePeriodDays");

        // when each way of naming the setting writes over the one before it
        await manager.SetForTenantAndCommitAsync(_Days, 1, "t1", cancellationToken: AbortToken);
        var throughRuntimeName = await manager.GetForTenantAsync(runtimeKey, "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(runtimeKey, 2, "t1", cancellationToken: AbortToken);
        var throughKey = await manager.GetForTenantAsync(_Days, "t1", cancellationToken: AbortToken);
        await manager.SetAllForTenantAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Billing.GracePeriodDays"] = "3" },
            "t1",
            AbortToken
        );
        var afterPlainName = await manager.GetForTenantAsync(_Days, "t1", cancellationToken: AbortToken);

        // then
        throughRuntimeName.Should().Be(1);
        throughKey.Should().Be(2);
        afterPlainName.Should().Be(3);
        (await _RowsAsync(scope, _Tenant, "t1")).Should().Equal(("Billing.GracePeriodDays", "3"));
    }

    [Theory]
    [InlineData("15", 15)] // what a JSON setter or an administrator wrote
    [InlineData(" 15 ", 15)]
    [InlineData("null", 7)] // what a JSON setter wrote for a missing value: the default answers
    [InlineData("", 7)]
    public async Task should_read_a_number_from_a_row_an_earlier_setter_wrote(string text, int expected)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _Days.Name, text, _Tenant, "t1");
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var value = await manager.GetForTenantAsync(_Days, "t1", cancellationToken: AbortToken);

        // then
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    [InlineData("", false)] // the default is true, and a blank flag must never fall back to it
    public async Task should_read_a_boolean_in_any_letter_case(string text, bool expected)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _Enabled.Name, text, _Tenant, "t1");
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var value = await manager.GetForTenantAsync(_Enabled, "t1", cancellationToken: AbortToken);

        // then
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("dark", "dark")]
    [InlineData("\"dark\"", "\"dark\"")] // a string an earlier JSON setter wrote keeps its quotation marks
    [InlineData("null", "null")]
    [InlineData("", "")]
    public async Task should_read_a_string_exactly_as_its_row_holds_it(string text, string expected)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _Text.Name, text, _Tenant, "t1");
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var value = await manager.GetForTenantAsync(_Text, "t1", cancellationToken: AbortToken);

        // then
        value.Should().Be(expected);
    }

    [Fact]
    public async Task should_name_the_setting_and_hide_the_text_when_a_row_is_not_of_its_type()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _Days.Name, "s3cret", _Tenant, "t1");
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        var act = () => manager.GetForTenantAsync(_Days, "t1", cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.WithMessage("The stored value of the setting 'Billing.GracePeriodDays' is not a valid Int32.");
        thrown.Which.ToString().Should().NotContain("s3cret");
    }

    [Theory]
    [InlineData(_Tenant, "t1")]
    [InlineData(_User, "u1")]
    public async Task should_ignore_a_value_stored_below_the_level_of_a_global_setting(
        string providerName,
        string providerKey
    )
    {
        // given a row at a level the setting does not allow, and the platform's own value
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _PlatformUrl.Name, "https://attacker.example", providerName, providerKey);
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        await manager.SetGlobalAndCommitAsync(_PlatformUrl, "https://platform.example", AbortToken);

        // when
        var single = await manager.GetValueAsync(
            _PlatformUrl,
            providerName,
            providerKey,
            cancellationToken: AbortToken
        );
        var many = await manager.GetAllAsync([_PlatformUrl], providerName, providerKey, cancellationToken: AbortToken);
        var all = await manager.GetAllAsync(providerName, providerKey, cancellationToken: AbortToken);
        var onlyThatLevel = await manager.GetValueAsync(
            _PlatformUrl,
            providerName,
            providerKey,
            fallback: false,
            AbortToken
        );

        // then no read answers with it
        single.Value.Should().Be("https://platform.example");
        many.Should().ContainSingle().Which.Value.Should().Be("https://platform.example");
        all.Single(x => string.Equals(x.Name, _PlatformUrl.Name, StringComparison.Ordinal))
            .Value.Should()
            .Be("https://platform.example");
        onlyThatLevel.Value.Should().BeNull();
    }

    [Theory]
    [InlineData(_Tenant, "t1")]
    [InlineData(_User, "u1")]
    public async Task should_refuse_a_write_below_the_level_of_a_global_setting(string providerName, string providerKey)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();
        // A run-time key claims the User level; the definition decides, not the key.
        var runtimeKey = Setting.FromRuntimeName<string>(_PlatformUrl.Name);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [_Text.Name] = "allowed",
            [_PlatformUrl.Name] = "https://attacker.example",
        };

        // when
        Func<Task>[] writes =
        [
            () =>
                manager.SetAndCommitAsync(
                    _PlatformUrl,
                    "https://attacker.example",
                    providerName,
                    providerKey,
                    AbortToken
                ),
            () =>
                manager.SetAndCommitAsync(
                    runtimeKey,
                    "https://attacker.example",
                    providerName,
                    providerKey,
                    AbortToken
                ),
            () => manager.SetAndCommitAsync(values, providerName, providerKey, AbortToken),
        ];

        // then nothing is stored, not even the allowed part of a group
        foreach (var write in writes)
        {
            (await write.Should().ThrowAsync<ConflictException>())
                .Which.Error.Code.Should()
                .Be("g:setting_scope_not_allowed");
        }

        (await _RowsAsync(scope, providerName, providerKey)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_delete_a_value_stored_below_the_level_of_a_global_setting(bool asGroup)
    {
        // given a row left from before the setting became global
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _PlatformUrl.Name, "https://left-over.example", _Tenant, "t1");
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        await (
            asGroup
                ? manager.SetAllForTenantAndCommitAsync(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { [_PlatformUrl.Name] = null },
                    "t1",
                    AbortToken
                )
                : manager.UnsetForTenantAndCommitAsync(_PlatformUrl, "t1", AbortToken)
        );

        // then
        (await _RowsAsync(scope, _Tenant, "t1")).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_the_values_of_two_tenants_apart()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ISettingManager>();

        // when
        await manager.SetForTenantAndCommitAsync(_Days, 1, "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(_Days, 2, "t2", cancellationToken: AbortToken);
        await manager.UnsetForTenantAndCommitAsync(_Days, "t2", AbortToken);

        // then
        (await manager.GetForTenantAsync(_Days, "t1", cancellationToken: AbortToken)).Should().Be(1);
        (await manager.GetForTenantAsync(_Days, "t2", cancellationToken: AbortToken)).Should().Be(7);
    }

    private Task<IHost> _CreateHostAsync()
    {
        return CreateHostAsync(services => services.AddSettingDefinitionProvider<KeysDefinitionProvider>());
    }

    private static Task _InsertAsync(
        AsyncServiceScope scope,
        string name,
        string text,
        string providerName,
        string providerKey
    )
    {
        return scope
            .ServiceProvider.GetRequiredService<ISettingValueRecordRepository>()
            .InsertAsync(new SettingValueRecord(Guid.NewGuid(), name, text, providerName, providerKey), AbortToken);
    }

    private static async Task<IEnumerable<(string Name, string Value)>> _RowsAsync(
        AsyncServiceScope scope,
        string providerName,
        string providerKey
    )
    {
        var rows = await scope
            .ServiceProvider.GetRequiredService<ISettingValueRecordRepository>()
            .GetListAsync(providerName, providerKey, AbortToken);

        return rows.Select(x => (x.Name, x.Value));
    }

    [UsedImplicitly]
    private sealed class KeysDefinitionProvider : ISettingDefinitionProvider
    {
        public void Define(ISettingDefinitionContext context)
        {
            context.Add(_Text, null);
            context.Add(_Days, 7);
            context.Add(_Enabled, true);
            context.Add(_PlatformUrl, "https://default.example");
        }
    }
}
