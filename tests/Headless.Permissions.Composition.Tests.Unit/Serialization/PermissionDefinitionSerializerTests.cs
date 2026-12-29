// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless;
using Headless.Permissions;
using Headless.Primitives;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests.Serialization;

public sealed class PermissionDefinitionSerializerTests : TestBase
{
    private readonly PermissionDefinitionSerializer _sut;

    public PermissionDefinitionSerializerTests()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _sut = new PermissionDefinitionSerializer(guidGenerator, Options.Create(new PermissionsStorageOptions()));
    }

    #region Test 112: should_serialize_permission_to_record

    [Fact]
    public void should_serialize_permission_to_record()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup", "Test Group Display");
        var permission = group.AddChild(
            Permission.FromRuntimeName("TestPermission"),
            "Test Permission Display",
            isEnabled: true
        );

        // when
        var record = _sut.Serialize(permission, group);

        // then
        record.Name.Should().Be("TestPermission");
        record.DisplayName.Should().Be("Test Permission Display");
        record.GroupName.Should().Be("TestGroup");
        record.IsEnabled.Should().BeTrue();
        record.ParentName.Should().BeNull();
    }

    #endregion

    #region Test 113: should_serialize_group_to_record

    [Fact]
    public void should_serialize_group_to_record()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup", "Test Group Display");

        // when
        var record = _sut.Serialize(group);

        // then
        record.Name.Should().Be("TestGroup");
        record.DisplayName.Should().Be("Test Group Display");
    }

    #endregion

    #region Test 114: should_serialize_properties_as_json

    [Fact]
    public void should_serialize_properties_to_extra_properties()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup", "Test Group Display");
        group["CustomKey"] = "CustomValue";
        group["NumberKey"] = 42;

        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"), "Test Permission Display");
        permission["PermissionKey"] = "PermissionValue";

        // when
        var groupRecord = _sut.Serialize(group);
        var permissionRecord = _sut.Serialize(permission, group);

        // then - group properties transferred to extra properties
        groupRecord.ExtraProperties.Should().ContainKey("CustomKey");
        groupRecord.ExtraProperties["CustomKey"].Should().Be("CustomValue");
        groupRecord.ExtraProperties.Should().ContainKey("NumberKey");
        // The record holds what the store reads back, so it compares equal to the stored record: an int is a long.
        groupRecord.ExtraProperties["NumberKey"].Should().Be(42L);

        // then - permission properties transferred to extra properties
        permissionRecord.ExtraProperties.Should().ContainKey("PermissionKey");
        permissionRecord.ExtraProperties["PermissionKey"].Should().Be("PermissionValue");
    }

    #endregion

    [Fact]
    public void should_match_the_stored_records_after_a_storage_round_trip_of_their_extra_properties()
    {
        // given — properties the store reads back as other CLR types (an int as a long, an enum as its name, an array
        // as JSON)
        var group = new PermissionGroupDefinition("Billing");
        group["Order"] = 5;
        group["Kind"] = DayOfWeek.Monday;
        var permission = group.AddChild(Permission.FromRuntimeName("Invoices"));
        permission["Group"] = "Billing";
        permission["Tags"] = new[] { "a", "b" };
        var groupRecord = _sut.Serialize(group);
        var permissionRecord = _sut.Serialize(permission, group);
        var storedGroup = _sut.Serialize(group);
        var storedPermission = _sut.Serialize(permission, group);
        _ReplaceWithStoredBag(storedGroup);
        _ReplaceWithStoredBag(storedPermission);

        // when
        var sameGroup = groupRecord.HasSameData(storedGroup);
        var samePermission = permissionRecord.HasSameData(storedPermission);

        // then — otherwise every seed rewrites the definitions and seed verification reports the store stale forever
        sameGroup.Should().BeTrue();
        samePermission.Should().BeTrue();
    }

    private static void _ReplaceWithStoredBag(IHasExtraProperties record)
    {
        var json = JsonSerializer.Serialize(record.ExtraProperties, JsonConstants.DefaultStorageJsonOptions);
        record.ExtraProperties.Clear();

        foreach (
            var (key, value) in JsonSerializer.Deserialize<ExtraProperties>(
                json,
                JsonConstants.DefaultStorageJsonOptions
            ) ?? []
        )
        {
            record.ExtraProperties[key] = value;
        }
    }

    #region Test 115: should_serialize_providers_list

    [Fact]
    public void should_serialize_providers_list_as_comma_separated()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));
        permission.Providers.Add("Provider1");
        permission.Providers.Add("Provider2");
        permission.Providers.Add("Provider3");

        // when
        var record = _sut.Serialize(permission, group);

        // then
        record.Providers.Should().Be("Provider1,Provider2,Provider3");
    }

    #endregion

    #region Test 116: should_serialize_permission_with_parent_name

    [Fact]
    public void should_serialize_permission_with_parent_name()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var parent = group.AddChild(Permission.FromRuntimeName("ParentPermission"), "Parent Display");
        var child = parent.AddChild(Permission.FromRuntimeName("ChildPermission"), "Child Display");

        // when
        var record = _sut.Serialize(child, group);

        // then - record contains parent reference for later reconstruction
        record.Name.Should().Be("ChildPermission");
        record.DisplayName.Should().Be("Child Display");
        record.ParentName.Should().Be("ParentPermission");
        record.GroupName.Should().Be("TestGroup");
    }

    #endregion

    #region Test 117: should_serialize_all_groups_and_permissions

    [Fact]
    public void should_serialize_all_groups_and_permissions()
    {
        // given
        var group1 = new PermissionGroupDefinition("Group1", "Group 1 Display");
        group1.AddChild(Permission.FromRuntimeName("Permission1"), "Permission 1 Display");
        group1.AddChild(Permission.FromRuntimeName("Permission2"), "Permission 2 Display");

        var group2 = new PermissionGroupDefinition("Group2", "Group 2 Display");
        group2.AddChild(Permission.FromRuntimeName("Permission3"), "Permission 3 Display");

        // when
        var (groupRecords, permissionRecords) = _sut.Serialize([group1, group2]);

        // then - all groups serialized
        groupRecords.Should().HaveCount(2);
        groupRecords.Select(g => g.Name).Should().Contain(["Group1", "Group2"]);

        // then - all permissions serialized
        permissionRecords.Should().HaveCount(3);
        permissionRecords.Select(p => p.Name).Should().Contain(["Permission1", "Permission2", "Permission3"]);
    }

    #endregion

    #region Test 118: should_handle_null_properties

    [Fact]
    public void should_handle_null_properties()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));
        // No properties set - Properties dictionary is empty

        // when
        var groupRecord = _sut.Serialize(group);
        var permissionRecord = _sut.Serialize(permission, group);

        // then - empty properties result in empty extra properties
        groupRecord.ExtraProperties.Should().BeEmpty();
        permissionRecord.ExtraProperties.Should().BeEmpty();
    }

    #endregion

    #region Test 119: should_handle_empty_providers

    [Fact]
    public void should_handle_empty_providers()
    {
        // given
        var group = new PermissionGroupDefinition("TestGroup");
        var permission = group.AddChild(Permission.FromRuntimeName("TestPermission"));
        // No providers added - Providers list is empty

        // when
        var record = _sut.Serialize(permission, group);

        // then - empty providers list results in null
        record.Providers.Should().BeNull();
        record.IsSecurityCritical.Should().BeFalse();
        record.DependsOn.Should().BeNull();
    }

    #endregion

    [Fact]
    public void should_serialize_advisory_metadata_and_detect_diffs_and_patch()
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var original = group.AddChild(Permission.FromRuntimeName("Orders.Refund"));
        var updated = new PermissionGroupDefinition("Orders")
            .AddChild(Permission.FromRuntimeName("Orders.Refund"))
            .AddDependencies(Permission.FromRuntimeName("Orders.View"), Permission.FromRuntimeName("Payments.View"))
            .WithSecurityCritical();

        // when
        var originalRecord = _sut.Serialize(original, group);
        var updatedRecord = _sut.Serialize(updated, group);
        var changedCriticalOnly = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Refund",
            parentName: null,
            displayName: "Orders.Refund",
            isSecurityCritical: true
        );
        var changedDependsOnly = new PermissionDefinitionRecord(
            Guid.NewGuid(),
            "Orders",
            "Orders.Refund",
            parentName: null,
            displayName: "Orders.Refund",
            dependsOn: """["Orders.View"]"""
        );

        // then
        originalRecord.IsSecurityCritical.Should().BeFalse();
        originalRecord.DependsOn.Should().BeNull();
        updatedRecord.IsSecurityCritical.Should().BeTrue();
        updatedRecord.DependsOn.Should().Be("""["Orders.View","Payments.View"]""");
        PermissionDefinitionSerializer
            .DeserializeDependsOn(updatedRecord.DependsOn)
            .Should()
            .Equal("Orders.View", "Payments.View");
        PermissionDefinitionSerializer.DeserializeDependsOn(null).Should().BeEmpty();
        PermissionDefinitionSerializer.DeserializeDependsOn("null").Should().BeEmpty();

        originalRecord.HasSameData(changedCriticalOnly).Should().BeFalse();
        originalRecord.HasSameData(changedDependsOnly).Should().BeFalse();

        originalRecord.Patch(updatedRecord);
        originalRecord.HasSameData(updatedRecord).Should().BeTrue();
        originalRecord.IsSecurityCritical.Should().BeTrue();
        originalRecord.DependsOn.Should().Be("""["Orders.View","Payments.View"]""");
    }

    [Fact]
    public void should_refuse_a_provider_list_longer_than_its_column()
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var fits = group.AddChild(Permission.FromRuntimeName("Orders.View"));
        fits.Providers.Add(new string('a', PermissionDefinitionRecordConstants.ProvidersMaxLength));
        var tooLong = group.AddChild(Permission.FromRuntimeName("Orders.Refund"));
        tooLong.Providers.Add("Role");
        tooLong.Providers.Add(new string('a', PermissionDefinitionRecordConstants.ProvidersMaxLength - 4));

        // when
        var act = () => _sut.Serialize(tooLong, group);

        // then — the joined value is what the column holds, separators included
        _sut.Serialize(fits, group)
            .Providers.Should()
            .HaveLength(PermissionDefinitionRecordConstants.ProvidersMaxLength);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Custom,A")]
    public void should_refuse_blank_or_separator_provider_name_and_name_the_permission(string? badProvider)
    {
        // given
        var group = new PermissionGroupDefinition("Orders");
        var permission = group.AddChild(Permission.FromRuntimeName("Orders.Refund"));
        permission.Providers.Add("Role");
        permission.Providers.Add(badProvider!);

        // when
        var act = () => _sut.Serialize(permission, group);

        // then
        if (badProvider is null)
        {
            act.Should().Throw<ArgumentNullException>().WithMessage("*Orders.Refund*");
        }
        else
        {
            act.Should().Throw<ArgumentException>().WithMessage("*Orders.Refund*");
        }
    }
}
