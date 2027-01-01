// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Checks;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: ConfigurationSchema(
    SetupAuditLog.OptionsSectionPath,
    typeof(AuditLogOptions),
    ExclusionPaths = [
        nameof(AuditLogOptions.SensitiveValueTransformer),
        nameof(AuditLogOptions.EntityFilter),
        nameof(AuditLogOptions.PropertyFilter),
    ]
)]

namespace Headless.AuditLog;

/// <summary>Extension methods for registering the audit log.</summary>
public static class SetupAuditLog
{
    /// <summary>The canonical configuration section path for <see cref="AuditLogOptions"/> (<c>Headless:AuditLog</c>).</summary>
    public const string OptionsSectionPath = "Headless:AuditLog";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers audit log options without a storage provider. Internal funnel used by the
        /// public builder overload so <see cref="AuditLogOptions"/> is registered exactly once;
        /// public consumers must call <c>AddHeadlessAuditLog(setup =&gt; setup.Use...)</c> and add
        /// exactly one storage provider.
        /// </summary>
        internal IServiceCollection AddHeadlessAuditLog(Action<AuditLogOptions>? configure = null)
        {
            services.AddOptions<AuditLogOptions, AuditLogOptionsValidator>();
            services.AddOptions<AuditLogRetentionOptions, AuditLogRetentionOptionsValidator>();
            services.AddMetrics();
            services.TryAddSingleton<AuditLogMetrics>();
            services.TryAddSingleton(TimeProvider.System);

            if (configure is not null)
            {
                services.Configure(configure);
            }

            return services;
        }

        /// <summary>
        /// Registers the audit log + the configured storage provider. Exactly one
        /// <c>setup.Use…</c> call (EntityFramework, PostgreSql, or SqlServer) is required.
        /// </summary>
        public HeadlessAuditLogBuilder AddHeadlessAuditLog(Action<HeadlessAuditLogSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessAuditLogSetupBuilder(services);
            configure(setup);

            // Single AuditLogOptions registration funneled through the no-args overload so consumers
            // don't have to call AddHeadlessAuditLog twice. ConfigureOptions calls on the builder
            // register directly on services in call order.
            services.AddHeadlessAuditLog();

            services.GuardSingleStorageProvider(
                setup.Extensions.Count,
                setup.Extensions.Count == 1 ? setup.Extensions.Single().GetType().FullName ?? "unknown" : "unknown",
                "Headless.AuditLog",
                ["UseEntityFramework", "UsePostgreSql", "UseSqlServer"],
                static name => new AuditLogStorageProviderRegistration(name)
            );

            var storageExtension = setup.Extensions[0];
            storageExtension.AddServices(services);
            // Targets run in registration order and share one time budget. Registered after the storage's own, so a
            // slow purge never takes the time of the target that creates the months audited writes need.
            services.AddRetentionTarget<AuditLogRetentionTarget>();

            foreach (var postStorageAction in setup.PostStorageActions)
            {
                postStorageAction(services, storageExtension);
            }

            return new HeadlessAuditLogBuilder(services);
        }
    }

    private sealed record AuditLogStorageProviderRegistration(string Provider);
}
