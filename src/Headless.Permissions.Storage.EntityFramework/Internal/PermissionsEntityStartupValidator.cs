// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework.Internal;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Permissions.Internal;

// Resolves the factory inside ValidateAsync rather than injecting it: the startup runner constructs every validator
// up front, so a missing factory in the constructor would fail the runner itself with an opaque activation error
// before the required-service and singleton-lifetime checks could report it.
internal sealed class PermissionsEntityStartupValidator<TContext>(IServiceProvider services) : IHeadlessStartupValidator
    where TContext : DbContext
{
    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var dbFactory = scope.ServiceProvider.GetService<IDbContextFactory<TContext>>();

        if (dbFactory is null)
        {
            return;
        }

        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        _EnsureEntity(context, typeof(PermissionGrantRecord), nameof(PermissionGrantRecord));
        _EnsureEntity(context, typeof(PermissionGrantScope), nameof(PermissionGrantScope));
        _EnsureEntity(context, typeof(PermissionDefinitionRecord), nameof(PermissionDefinitionRecord));
        _EnsureEntity(context, typeof(PermissionGroupDefinitionRecord), nameof(PermissionGroupDefinitionRecord));
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionGrantRecord),
            nameof(PermissionGrantRecord.TenantId),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionGrantRecord),
            nameof(PermissionGrantRecord.ProviderKey),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionGrantRecord),
            nameof(PermissionGrantRecord.Name),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionGrantRecord),
            nameof(PermissionGrantRecord.ProviderName),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionDefinitionRecord),
            nameof(PermissionDefinitionRecord.GroupName),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionDefinitionRecord),
            nameof(PermissionDefinitionRecord.Name),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionDefinitionRecord),
            nameof(PermissionDefinitionRecord.ParentName),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );
        SqlServerScopeCollation.EnsureConfigured(
            context,
            typeof(PermissionGroupDefinitionRecord),
            nameof(PermissionGroupDefinitionRecord.Name),
            nameof(HeadlessPermissionsModelBuilderExtensions.ConfigureHeadlessPermissions)
        );

        // The seeder saves the definitions of the host. Without definitions, or with the seeder off, the host may only
        // read, and then no save raises an event.
        if (
            services.GetRequiredService<IOptions<PermissionManagementOptions>>().Value.SaveStaticPermissionsToDatabase
            && (
                await services
                    .GetRequiredService<IStaticPermissionDefinitionStore>()
                    .GetGroupsAsync(cancellationToken)
                    .ConfigureAwait(false)
            ).Count != 0
        )
        {
            DomainEventDispatcherCheck.EnsureRegistered(context, services, "Headless.Permissions");
        }
    }

    private static void _EnsureEntity(DbContext context, Type entityType, string entityName)
    {
        if (context.Model.FindEntityType(entityType) is not null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Headless.Permissions: the registered DbContext `{context.GetType().FullName}` does not contain `{entityName}`. "
                + "Call `modelBuilder.ConfigureHeadlessPermissions(this)` in your `OnModelCreating`."
        );
    }
}
