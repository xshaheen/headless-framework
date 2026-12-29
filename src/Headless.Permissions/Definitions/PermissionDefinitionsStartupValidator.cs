// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

/// <summary>
/// Validates the static permission definitions catalog during host startup (and <c>check</c>) so duplicate names,
/// unknown <see cref="PermissionDefinition.DependsOn"/> targets, and dependency cycles fail fast before serving.
/// It also fails the start when a module declares a permission key that no provider defines.
/// </summary>
/// <remarks>
/// With <see cref="PermissionManagementOptions.IsDynamicPermissionStoreEnabled"/> on, another application may define the
/// key, and the start does not read the database to find out. <see cref="PermissionDefinitionsWarmup"/> compares the
/// keys then, once it has loaded the stored definitions.
/// </remarks>
internal sealed class PermissionDefinitionsStartupValidator(
    IStaticPermissionDefinitionStore staticStore,
    IEnumerable<DeclaredKeys<Permission>> declaredKeys,
    IOptions<PermissionManagementOptions> optionsAccessor,
    IServiceScopeFactory scopes
) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        var definitions = await staticStore.GetAllPermissionsAsync(cancellationToken).ConfigureAwait(false);

        if (optionsAccessor.Value.IsDynamicPermissionStoreEnabled)
        {
            return;
        }

        var problem = declaredKeys.DescribeUndefined<Permission, IPermissionDefinitionProvider>(
            definitions.Select(static definition => definition.Name),
            "permission",
            scopes
        );

        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }
}
