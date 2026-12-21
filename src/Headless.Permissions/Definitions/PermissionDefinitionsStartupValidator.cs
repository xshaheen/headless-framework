// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Permissions;

/// <summary>
/// Validates the static permission definitions catalog during host startup (and <c>check</c>) so duplicate names,
/// unknown <see cref="PermissionDefinition.DependsOn"/> targets, and dependency cycles fail fast before serving.
/// </summary>
internal sealed class PermissionDefinitionsStartupValidator(IStaticPermissionDefinitionStore staticStore)
    : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken) =>
        staticStore.GetAllPermissionsAsync(cancellationToken);
}
