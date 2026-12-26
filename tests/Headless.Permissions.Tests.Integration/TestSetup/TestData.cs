// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Permissions;

namespace Tests.TestSetup;

public static class TestData
{
    public static readonly Faker Faker = new();

    // Definition names are unique keys: a one-letter random name collides with a sibling often enough to throw a
    // duplicate-name error, and a short one can match the 5-10 character name the "not defined" tests look up. Sixteen
    // characters or more makes both practically impossible.
    private static string _UniqueName(int maxLength) => Faker.Random.String2(16, maxLength);

    public static PermissionGroupDefinition AddGeneratedGroup(this IPermissionDefinitionContext context)
    {
        return context.AddGroup(
            name: _UniqueName(PermissionGroupDefinitionRecordConstants.NameMaxLength),
            displayName: Faker.Random.String2(1, PermissionGroupDefinitionRecordConstants.DisplayNameMaxLength)
        );
    }

    /// <summary>
    /// Replays a prebuilt <paramref name="source"/> group (and all of its permissions, recursively) into
    /// <paramref name="context"/> using only the public string-based API — the interface no longer exposes
    /// an instance-taking <c>AddGroup(PermissionGroupDefinition)</c> overload.
    /// </summary>
    public static PermissionGroupDefinition AddGroup(
        this IPermissionDefinitionContext context,
        PermissionGroupDefinition source
    )
    {
        var group = context.AddGroup(source.Name, source.DisplayName);

        foreach (var permission in source.Permissions)
        {
            _ReplayPermission(group, permission);
        }

        return group;
    }

    private static void _ReplayPermission(ICanAddChildPermission parent, PermissionDefinition source)
    {
        var permission = parent.AddChild(Permission.FromRuntimeName(source.Name), source.DisplayName, source.IsEnabled);
        permission.IsSecurityCritical = source.IsSecurityCritical;

        if (source.Providers.Count != 0)
        {
            permission.Providers.AddRange(source.Providers);
        }

        foreach (var dependency in source.DependsOn)
        {
            permission.AddDependency(Permission.FromRuntimeName(dependency));
        }

        foreach (var (key, value) in source.ExtraProperties)
        {
            permission[key] = value;
        }

        foreach (var child in source.Children)
        {
            _ReplayPermission(permission, child);
        }
    }

    public static PermissionDefinition AddGeneratedDefinition(this PermissionGroupDefinition group)
    {
        return group.AddChild(
            Permission.FromRuntimeName(_UniqueName(PermissionDefinitionRecordConstants.NameMaxLength)),
            displayName: Faker.Random.String2(1, PermissionDefinitionRecordConstants.DisplayNameMaxLength),
            isEnabled: true
        );
    }

    public static PermissionGroupDefinition CreateGroupDefinition(int children = 3)
    {
        var context = new PermissionDefinitionContext();

        var group = context.AddGeneratedGroup();

        for (var i = 0; i < children; i++)
        {
            group.AddGeneratedDefinition();
        }

        return group;
    }
}
