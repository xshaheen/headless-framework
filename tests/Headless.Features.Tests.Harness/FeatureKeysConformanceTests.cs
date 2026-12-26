// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Features;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// What a typed key writes to and reads from the store, on every features storage: the row's name and text, and what a
/// row written as plain text reads as. A storage binds it by building a host.
/// </summary>
public abstract class FeatureKeysConformanceTests : TestBase
{
    private const string _Tenant = FeatureValueProviderNames.Tenant;

    // Names a normalizer would change: mixed case, a dot, a dash, an underscore, a colon, and a letter outside ASCII.
    private static readonly Feature<string?> _Text = new("Catalog.Label-Ü_v2:Main");
    private static readonly Feature<int> _MaxUsers = new("Catalog.MaxUsers");
    private static readonly Feature<bool> _Reports = new("Catalog.reportsEnabled");

    /// <summary>
    /// Builds a host over an empty features store that is ready for reads and writes, with
    /// <paramref name="configureServices"/> applied last.
    /// </summary>
    protected abstract Task<IHost> CreateHostAsync(Action<IServiceCollection> configureServices);

    [Fact]
    public async Task should_store_a_value_under_the_exact_name_and_text_of_its_key()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        await manager.SetForTenantAndCommitAsync(_Text, "plain \"text\"", "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(_MaxUsers, 30, "t1", cancellationToken: AbortToken);
        await manager.GrantToTenantAndCommitAsync(_Reports, "t1", cancellationToken: AbortToken);

        // then a string is stored as it is, and every other type as JSON
        (await _RowsAsync(scope, "t1"))
            .Should()
            .BeEquivalentTo([
                ("Catalog.Label-Ü_v2:Main", "plain \"text\""),
                ("Catalog.MaxUsers", "30"),
                ("Catalog.reportsEnabled", "true"),
            ]);
    }

    [Fact]
    public async Task should_reach_the_same_row_through_a_key_a_run_time_name_and_a_plain_name()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();
        var runtimeKey = Feature.FromRuntimeName<int>("Catalog.MaxUsers");

        // when each way of naming the feature writes over the one before it
        await manager.SetForTenantAndCommitAsync(_MaxUsers, 1, "t1", cancellationToken: AbortToken);
        var throughRuntimeName = await manager.GetForTenantAsync(runtimeKey, "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(runtimeKey, 2, "t1", cancellationToken: AbortToken);
        var throughKey = await manager.GetForTenantAsync(_MaxUsers, "t1", cancellationToken: AbortToken);
        await manager.SetAllForTenantAndCommitAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Catalog.MaxUsers"] = "3" },
            "t1",
            AbortToken
        );
        var afterPlainName = await manager.GetForTenantAsync(_MaxUsers, "t1", cancellationToken: AbortToken);

        // then
        throughRuntimeName.Should().Be(1);
        throughKey.Should().Be(2);
        afterPlainName.Should().Be(3);
        (await _RowsAsync(scope, "t1")).Should().Equal(("Catalog.MaxUsers", "3"));
    }

    [Theory]
    [InlineData("15", 15)]
    [InlineData("null", 7)] // JSON for a missing value: the default answers
    [InlineData("", 7)]
    public async Task should_read_a_number_from_a_row_an_earlier_setter_wrote(string text, int expected)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _MaxUsers.Name, text);
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        var value = await manager.GetForTenantAsync(_MaxUsers, "t1", cancellationToken: AbortToken);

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
        await _InsertAsync(scope, _Reports.Name, text);
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        var value = await manager.GetForTenantAsync(_Reports, "t1", cancellationToken: AbortToken);

        // then
        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("gold")]
    [InlineData("\"gold\"")] // a string that was stored as JSON keeps its quotation marks
    [InlineData("")]
    public async Task should_read_a_string_exactly_as_its_row_holds_it(string text)
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _Text.Name, text);
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        var value = await manager.GetForTenantAsync(_Text, "t1", cancellationToken: AbortToken);

        // then
        value.Should().Be(text);
    }

    [Fact]
    public async Task should_name_the_feature_and_hide_the_text_when_a_row_is_not_of_its_type()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        await _InsertAsync(scope, _MaxUsers.Name, "s3cret");
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        var act = () => manager.GetForTenantAsync(_MaxUsers, "t1", cancellationToken: AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.WithMessage("The stored value of the feature 'Catalog.MaxUsers' is not a valid Int32.");
        thrown.Which.ToString().Should().NotContain("s3cret");
    }

    [Fact]
    public async Task should_keep_the_values_of_two_tenants_apart()
    {
        // given
        using var host = await _CreateHostAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IFeatureManager>();

        // when
        await manager.SetForTenantAndCommitAsync(_MaxUsers, 1, "t1", cancellationToken: AbortToken);
        await manager.SetForTenantAndCommitAsync(_MaxUsers, 2, "t2", cancellationToken: AbortToken);
        await manager.UnsetForTenantAndCommitAsync(_MaxUsers, "t2", AbortToken);

        // then
        (await manager.GetForTenantAsync(_MaxUsers, "t1", cancellationToken: AbortToken)).Should().Be(1);
        (await manager.GetForTenantAsync(_MaxUsers, "t2", cancellationToken: AbortToken)).Should().Be(7);
    }

    private Task<IHost> _CreateHostAsync()
    {
        return CreateHostAsync(services => services.AddFeatureDefinitionProvider<KeysDefinitionProvider>());
    }

    private static Task _InsertAsync(AsyncServiceScope scope, string name, string text)
    {
        return scope
            .ServiceProvider.GetRequiredService<IFeatureValueRecordRepository>()
            .InsertAsync(new FeatureValueRecord(Guid.NewGuid(), name, text, _Tenant, "t1"), AbortToken);
    }

    private static async Task<IEnumerable<(string Name, string Value)>> _RowsAsync(
        AsyncServiceScope scope,
        string providerKey
    )
    {
        var rows = await scope
            .ServiceProvider.GetRequiredService<IFeatureValueRecordRepository>()
            .GetListAsync(_Tenant, providerKey, AbortToken);

        return rows.Select(x => (x.Name, x.Value));
    }

    [UsedImplicitly]
    private sealed class KeysDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context)
        {
            var group = context.AddGroup("Catalog");
            group.AddChild(_Text, null);
            group.AddChild(_MaxUsers, 7);
            group.AddChild(_Reports, true);
        }
    }
}
