// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Setup;

public sealed class PermissionsColumnLengthTests : TestBase
{
    [Fact]
    public void should_default_every_column_length_to_its_record_constant()
    {
        // given — a consumer that configures nothing must get the schema the constants always produced
        var options = new PermissionsStorageOptions();

        // then
        options.PermissionGrantsNameMaxLength.Should().Be(PermissionGrantRecordConstants.NameMaxLength);
        options.PermissionGrantsProviderNameMaxLength.Should().Be(PermissionGrantRecordConstants.ProviderNameMaxLength);
        options.PermissionGrantsTenantIdMaxLength.Should().Be(PermissionGrantRecordConstants.TenantIdMaxLength);
        options.PermissionGrantsProviderKeyMaxLength.Should().Be(PermissionGrantRecordConstants.ProviderKeyMaxLength);
        options.PermissionDefinitionsNameMaxLength.Should().Be(PermissionDefinitionRecordConstants.NameMaxLength);
        options
            .PermissionDefinitionsDisplayNameMaxLength.Should()
            .Be(PermissionDefinitionRecordConstants.DisplayNameMaxLength);
        options
            .PermissionDefinitionsProvidersMaxLength.Should()
            .Be(PermissionDefinitionRecordConstants.ProvidersMaxLength);
        options
            .PermissionGroupDefinitionsNameMaxLength.Should()
            .Be(PermissionGroupDefinitionRecordConstants.NameMaxLength);
        options
            .PermissionGroupDefinitionsDisplayNameMaxLength.Should()
            .Be(PermissionGroupDefinitionRecordConstants.DisplayNameMaxLength);
    }

    [Fact]
    public void should_carry_configured_lengths_through_registration_to_the_resolved_options()
    {
        // given
        using var provider = _Provider(options => options.PermissionGrantsProviderKeyMaxLength = 128);

        // when
        var resolved = provider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;

        // then
        resolved.PermissionGrantsProviderKeyMaxLength.Should().Be(128);
        resolved.PermissionGrantsNameMaxLength.Should().Be(PermissionGrantRecordConstants.NameMaxLength);
    }

    [Theory]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGrantsNameMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGrantsProviderNameMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGrantsTenantIdMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGrantsProviderKeyMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionDefinitionsNameMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionDefinitionsDisplayNameMaxLength), false)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionDefinitionsProvidersMaxLength), false)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGroupDefinitionsNameMaxLength), true)]
    [InlineData(nameof(PermissionsStorageOptions.PermissionGroupDefinitionsDisplayNameMaxLength), false)]
    public void should_reject_a_column_length_outside_one_to_four_thousand(string option, bool indexed)
    {
        // given — 4000 is the widest sized nvarchar on SQL Server, the narrowest of the supported databases; an
        // indexed column also stays inside SQL Server's 1700-byte index key, which 4000 characters overflow
        var property = typeof(PermissionsStorageOptions).GetProperty(option)!;

        foreach (var (length, accepted) in new[] { (0, false), (1, true), (4000, !indexed), (4001, false) })
        {
            using var provider = _Provider(options => property.SetValue(options, length));

            // when
            var act = () => provider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;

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
        // given — a permission name one character past the default column
        var group = new PermissionGroupDefinition("Group", "Group");
        var permission = group.AddChild(
            Permission.FromRuntimeName(new string('p', PermissionDefinitionRecordConstants.NameMaxLength + 1)),
            "P"
        );

        // when
        var refuse = () => _Serializer(new PermissionsStorageOptions()).Serialize(permission, group);
        var record = _Serializer(new PermissionsStorageOptions { PermissionDefinitionsNameMaxLength = 200 })
            .Serialize(permission, group);

        // then
        refuse.Should().Throw<ArgumentOutOfRangeException>();
        record.Name.Should().Be(permission.Name);
    }

    [Fact]
    public void should_refuse_a_group_name_longer_than_its_configured_column()
    {
        // given
        var group = new PermissionGroupDefinition(new string('g', 11), "Group");
        var serializer = _Serializer(new PermissionsStorageOptions { PermissionGroupDefinitionsNameMaxLength = 10 });

        // when
        var act = () => serializer.Serialize(group);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static PermissionDefinitionSerializer _Serializer(PermissionsStorageOptions options)
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());

        return new PermissionDefinitionSerializer(guidGenerator, Options.Create(options));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void should_reject_index_columns_wider_together_than_the_sql_server_index_key(int overflow, bool accepted)
    {
        // given — the widest PermissionGrants index holds every key column; nvarchar takes two bytes per character
        using var provider = _Provider(options =>
            options.PermissionGrantsProviderKeyMaxLength =
                850
                - (
                    options.PermissionGrantsTenantIdMaxLength
                    + options.PermissionGrantsNameMaxLength
                    + options.PermissionGrantsProviderNameMaxLength
                )
                + overflow
        );

        // when
        var act = () => provider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;

        // then
        if (accepted)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*PermissionGrants (*1702 bytes*1700-byte*PermissionGrantsProviderKeyMaxLength*");
        }
    }

    private static ServiceProvider _Provider(Action<PermissionsStorageOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage(configure);
            setup.UseSqlite("Data Source=:memory:");
        });

        return services.BuildServiceProvider();
    }
}
