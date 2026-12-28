// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Internal;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Settings.Internal;

/// <summary>
/// Startup validator that verifies the registered <typeparamref name="TContext"/> has been configured
/// with the Headless settings entities (<see cref="SettingValueRecord"/>,
/// <see cref="SettingValueScope"/>, and <see cref="SettingDefinitionRecord"/>). Throws at startup when the required EF model
/// configuration is missing.
/// </summary>
/// <typeparam name="TContext">The <see cref="DbContext"/> type to inspect at startup.</typeparam>
/// <param name="services">
/// Provider the factory is resolved from inside <c>ValidateAsync</c>, not the constructor: the startup runner builds every
/// validator up front, so a missing factory would otherwise fail its activation before the required-service check reports it.
/// </param>
internal sealed class SettingsEntityStartupValidator<TContext>(IServiceProvider services) : IHeadlessStartupValidator
    where TContext : DbContext
{
    /// <summary>
    /// Verifies that <see cref="SettingValueRecord"/>, <see cref="SettingValueScope"/>, and
    /// <see cref="SettingDefinitionRecord"/> are registered in the EF model and that SQL Server compares setting
    /// and provider names and provider keys with binary collation.
    /// </summary>
    /// <param name="cancellationToken">Token to observe for cancellation.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <typeparamref name="TContext"/> lacks a required settings entity or its SQL Server collation.
    /// Ensure <c>modelBuilder.ConfigureHeadlessSettings(…)</c> is called in <c>OnModelCreating</c>.
    /// </exception>
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var dbFactory = scope.ServiceProvider.GetService<IDbContextFactory<TContext>>();

        if (dbFactory is null)
        {
            return;
        }

        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        _EnsureEntity(context, typeof(SettingValueRecord), nameof(SettingValueRecord));
        _EnsureEntity(context, typeof(SettingValueScope), nameof(SettingValueScope));
        _EnsureEntity(context, typeof(SettingDefinitionRecord), nameof(SettingDefinitionRecord));
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(SettingValueRecord),
            nameof(SettingValueRecord.ProviderKey),
            nameof(HeadlessSettingsModelBuilderExtensions.ConfigureHeadlessSettings)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(SettingValueRecord),
            nameof(SettingValueRecord.Name),
            nameof(HeadlessSettingsModelBuilderExtensions.ConfigureHeadlessSettings)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(SettingValueRecord),
            nameof(SettingValueRecord.ProviderName),
            nameof(HeadlessSettingsModelBuilderExtensions.ConfigureHeadlessSettings)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(SettingDefinitionRecord),
            nameof(SettingDefinitionRecord.Name),
            nameof(HeadlessSettingsModelBuilderExtensions.ConfigureHeadlessSettings)
        );

        // The seeder saves the definitions of the host. Without definitions, or with the seeder off, the host may only
        // read, and then no save raises an event.
        if (
            services.GetRequiredService<IOptions<SettingManagementOptions>>().Value.SaveStaticSettingsToDatabase
            && (
                await services
                    .GetRequiredService<IStaticSettingDefinitionStore>()
                    .GetAllAsync(cancellationToken)
                    .ConfigureAwait(false)
            ).Count != 0
        )
        {
            DomainEventDispatcherCheck.EnsureRegistered(context, services, "Headless.Settings");
        }
    }

    /// <summary>
    /// Asserts that <paramref name="entityType"/> is present in <paramref name="context"/>'s EF model.
    /// </summary>
    /// <param name="context">The <see cref="DbContext"/> whose model is inspected.</param>
    /// <param name="entityType">The CLR type to locate in the model.</param>
    /// <param name="entityName">Human-readable name used in the exception message.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="entityType"/> is not found in <paramref name="context"/>'s model.
    /// </exception>
    private static void _EnsureEntity(DbContext context, Type entityType, string entityName)
    {
        if (context.Model.FindEntityType(entityType) is not null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Headless.Settings: the registered DbContext `{context.GetType().FullName}` does not contain `{entityName}`. "
                + "Call `modelBuilder.ConfigureHeadlessSettings(this)` in your `OnModelCreating`."
        );
    }
}
