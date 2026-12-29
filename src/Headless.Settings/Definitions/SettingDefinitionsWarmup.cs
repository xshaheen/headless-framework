// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>
/// Loads the dynamic setting definitions into the store's in-process cache after the host starts, so the first request
/// that reads a setting does not wait on the database.
/// </summary>
/// <remarks>
/// The dynamic-store switch is an option, known only once options resolve, so the warm-up is always registered and
/// gates itself: with <see cref="SettingManagementOptions.IsDynamicSettingStoreEnabled"/> off it neither holds readiness
/// nor resolves the store, whose dependencies such a host may never have registered.
/// </remarks>
internal sealed partial class SettingDefinitionsWarmup(
    IServiceProvider services,
    IStaticSettingDefinitionStore staticStore,
    IEnumerable<DeclaredKeys<Setting>> declaredKeys,
    IOptions<SettingManagementOptions> optionsAccessor,
    IServiceScopeFactory scopes,
    ILogger<SettingDefinitionsWarmup> logger
) : IWarmup
{
    public string Name => "SettingDefinitions";

    public bool GatesReadiness => optionsAccessor.Value.IsDynamicSettingStoreEnabled;

    public async Task WarmUpAsync(CancellationToken cancellationToken)
    {
        if (!GatesReadiness)
        {
            return;
        }

        var stored = await services
            .GetRequiredService<IDynamicSettingDefinitionStore>()
            .GetAllAsync(cancellationToken)
            .ConfigureAwait(false);
        var definitions = await staticStore.GetAllAsync(cancellationToken).ConfigureAwait(false);

        // The start could not decide this without the stored definitions. A warning and not a failure: the application
        // that defines the key may be deployed after this one.
        var problem = declaredKeys.DescribeUndefined<Setting, ISettingDefinitionProvider>(
            definitions.Concat(stored).Select(static definition => definition.Name),
            "setting",
            scopes
        );

        if (problem is not null)
        {
            LogUndefinedKeys(logger, problem);
        }
    }

    [LoggerMessage(EventId = 1, EventName = "UndefinedSettingKeys", Level = LogLevel.Warning, Message = "{Problem}")]
    private static partial void LogUndefinedKeys(ILogger logger, string problem);
}
