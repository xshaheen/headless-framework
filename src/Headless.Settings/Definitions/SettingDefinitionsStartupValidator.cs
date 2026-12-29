// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>
/// Builds the static setting catalog during host startup (and <c>check</c>), so a definition provider that throws fails
/// the start instead of every setting read afterwards.
/// It also fails the start when a module declares a setting key that no provider defines.
/// </summary>
/// <remarks>
/// With <see cref="SettingManagementOptions.IsDynamicSettingStoreEnabled"/> on, another application may define the
/// key, and the start does not read the database to find out. <see cref="SettingDefinitionsWarmup"/> compares the
/// keys then, once it has loaded the stored definitions.
/// </remarks>
internal sealed class SettingDefinitionsStartupValidator(
    IStaticSettingDefinitionStore staticStore,
    IEnumerable<DeclaredKeys<Setting>> declaredKeys,
    IOptions<SettingManagementOptions> optionsAccessor,
    IServiceScopeFactory scopes
) : IHeadlessStartupValidator
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        var definitions = await staticStore.GetAllAsync(cancellationToken).ConfigureAwait(false);

        if (optionsAccessor.Value.IsDynamicSettingStoreEnabled)
        {
            return;
        }

        var problem = declaredKeys.DescribeUndefined<Setting, ISettingDefinitionProvider>(
            definitions.Select(static definition => definition.Name),
            "setting",
            scopes
        );

        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }
}
