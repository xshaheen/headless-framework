// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Setup;

public sealed class SettingsColumnLengthTests : TestBase
{
    [Fact]
    public void should_default_every_column_length_to_its_record_constant()
    {
        // given — a consumer that configures nothing must get the schema the constants always produced
        var options = new SettingsStorageOptions();

        // then
        options.SettingValuesNameMaxLength.Should().Be(SettingValueRecordConstants.NameMaxLength);
        options.SettingValuesValueMaxLength.Should().Be(SettingValueRecordConstants.ValueMaxLength);
        options.SettingValuesProviderNameMaxLength.Should().Be(SettingValueRecordConstants.ProviderNameMaxLength);
        options.SettingValuesProviderKeyMaxLength.Should().Be(SettingValueRecordConstants.ProviderKeyMaxLength);
        options.SettingDefinitionsNameMaxLength.Should().Be(SettingDefinitionRecordConstants.NameMaxLength);
        options
            .SettingDefinitionsDisplayNameMaxLength.Should()
            .Be(SettingDefinitionRecordConstants.DisplayNameMaxLength);
        options
            .SettingDefinitionsDescriptionMaxLength.Should()
            .Be(SettingDefinitionRecordConstants.DescriptionMaxLength);
        options
            .SettingDefinitionsDefaultValueMaxLength.Should()
            .Be(SettingDefinitionRecordConstants.DefaultValueMaxLength);
        options.SettingDefinitionsProvidersMaxLength.Should().Be(SettingDefinitionRecordConstants.ProvidersMaxLength);
    }

    [Fact]
    public void should_carry_configured_lengths_through_registration_to_the_resolved_options()
    {
        // given
        using var provider = _Provider(options => options.SettingValuesProviderKeyMaxLength = 128);

        // when
        var resolved = provider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;

        // then
        resolved.SettingValuesProviderKeyMaxLength.Should().Be(128);
        resolved.SettingValuesNameMaxLength.Should().Be(SettingValueRecordConstants.NameMaxLength);
    }

    [Theory]
    [InlineData(nameof(SettingsStorageOptions.SettingValuesNameMaxLength), true)]
    [InlineData(nameof(SettingsStorageOptions.SettingValuesValueMaxLength), false)]
    [InlineData(nameof(SettingsStorageOptions.SettingValuesProviderNameMaxLength), true)]
    [InlineData(nameof(SettingsStorageOptions.SettingValuesProviderKeyMaxLength), true)]
    [InlineData(nameof(SettingsStorageOptions.SettingDefinitionsNameMaxLength), true)]
    [InlineData(nameof(SettingsStorageOptions.SettingDefinitionsDisplayNameMaxLength), false)]
    [InlineData(nameof(SettingsStorageOptions.SettingDefinitionsDescriptionMaxLength), false)]
    [InlineData(nameof(SettingsStorageOptions.SettingDefinitionsDefaultValueMaxLength), false)]
    [InlineData(nameof(SettingsStorageOptions.SettingDefinitionsProvidersMaxLength), false)]
    public void should_reject_a_column_length_outside_one_to_four_thousand(string option, bool indexed)
    {
        // given — 4000 is the widest sized nvarchar on SQL Server, the narrowest of the supported databases; an
        // indexed column also stays inside SQL Server's 1700-byte index key, which 4000 characters overflow
        var property = typeof(SettingsStorageOptions).GetProperty(option)!;

        foreach (var (length, accepted) in new[] { (0, false), (1, true), (4000, !indexed), (4001, false) })
        {
            using var provider = _Provider(options => property.SetValue(options, length));

            // when
            var act = () => provider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;

            // then
            if (accepted)
            {
                act.Should().NotThrow();
            }
            else
            {
                act.Should().Throw<OptionsValidationException>().WithMessage($"*{option}*");
            }
        }
    }

    [Fact]
    public void should_refuse_a_definition_longer_than_its_configured_column_and_accept_it_once_raised()
    {
        // given — a setting name one character past the default column
        var setting = new SettingDefinition(new string('s', SettingDefinitionRecordConstants.NameMaxLength + 1));

        // when
        var refuse = () => _Serializer(new SettingsStorageOptions()).Serialize(setting);
        var record = _Serializer(new SettingsStorageOptions { SettingDefinitionsNameMaxLength = 200 })
            .Serialize(setting);

        // then
        refuse.Should().Throw<ArgumentOutOfRangeException>();
        record.Name.Should().Be(setting.Name);
    }

    [Fact]
    public void should_refuse_a_default_value_longer_than_its_configured_column()
    {
        // given
        var setting = new SettingDefinition("Name", defaultValue: new string('v', 11));
        var serializer = _Serializer(new SettingsStorageOptions { SettingDefinitionsDefaultValueMaxLength = 10 });

        // when
        var act = () => serializer.Serialize(setting);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static SettingDefinitionSerializer _Serializer(SettingsStorageOptions options)
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new SettingDefinitionSerializer(guidGenerator, Options.Create(options));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void should_reject_index_columns_wider_together_than_the_sql_server_index_key(int overflow, bool accepted)
    {
        // given — the widest SettingValues index holds every key column; nvarchar takes two bytes per character
        using var provider = _Provider(options =>
            options.SettingValuesProviderKeyMaxLength =
                850 - (options.SettingValuesNameMaxLength + options.SettingValuesProviderNameMaxLength) + overflow
        );

        // when
        var act = () => provider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;

        // then
        if (accepted)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*SettingValues (*1702 bytes*1700-byte*SettingValuesProviderKeyMaxLength*");
        }
    }

    private static ServiceProvider _Provider(Action<SettingsStorageOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureStorage(configure);
            setup.UseSqlite("Data Source=:memory:");
        });

        return services.BuildServiceProvider();
    }
}
