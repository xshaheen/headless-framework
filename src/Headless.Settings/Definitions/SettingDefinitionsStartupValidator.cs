// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Settings;

/// <summary>
/// Builds the static setting catalog during host startup (and <c>check</c>), so a definition provider that throws fails
/// the start instead of every setting read afterwards.
/// </summary>
internal sealed class SettingDefinitionsStartupValidator(IStaticSettingDefinitionStore staticStore)
    : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken) => staticStore.GetAllAsync(cancellationToken);
}
