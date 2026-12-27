// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.EntityFramework.Internal;
using Headless.Features;
using Headless.Hosting;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Extension members on <see cref="ModelBuilder"/> for registering Headless feature entity configurations.</summary>
[PublicAPI]
public static class HeadlessFeaturesModelBuilderExtensions
{
    extension(ModelBuilder modelBuilder)
    {
        /// <summary>
        /// Applies the Headless features entity configurations, resolving <see cref="FeaturesStorageOptions"/>
        /// from the <paramref name="context"/>'s service provider and the naming style from its database provider
        /// (snake_case on PostgreSQL, PascalCase elsewhere). On SQL Server, maps feature, group, and provider names and
        /// provider keys with a binary collation so values that differ in case or accent stay distinct. Call from
        /// <c>OnModelCreating</c> with <c>modelBuilder.ConfigureHeadlessFeatures(this)</c> to avoid injecting the
        /// options into the context.
        /// </summary>
        /// <param name="context">The <see cref="DbContext"/> whose service provider supplies <see cref="FeaturesStorageOptions"/>.</param>
        /// <returns>The same <see cref="ModelBuilder"/> instance for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
        public ModelBuilder ConfigureHeadlessFeatures(DbContext context)
        {
            Argument.IsNotNull(modelBuilder);
            Argument.IsNotNull(context);

            var options = context.GetService<IOptions<FeaturesStorageOptions>>().Value;
            var provider = context.Database.ProviderName;
            var style = HeadlessStorageNaming.ForProvider(provider);

            modelBuilder.ConfigureHeadlessFeatures(options, style);
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureValueRecord>().Property(x => x.Name),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureValueRecord>().Property(x => x.ProviderName),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureValueRecord>().Property(x => x.ProviderKey),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureValueScope>().Property(x => x.ProviderName),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureValueScope>().Property(x => x.ProviderKey),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureDefinitionRecord>().Property(x => x.GroupName),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureDefinitionRecord>().Property(x => x.Name),
                provider
            );
            SqlServerScopeCollation.Configure(
                modelBuilder.Entity<FeatureGroupDefinitionRecord>().Property(x => x.Name),
                provider
            );

            return modelBuilder;
        }

        /// <summary>Applies the Headless features entity configurations using the supplied <paramref name="options"/>.</summary>
        /// <param name="options">Storage options controlling table names and schema.</param>
        /// <param name="style">
        /// The naming style of the database the model targets. It must match the database: the raw providers and
        /// <c>ConfigureHeadlessFeatures(DbContext)</c> use <see cref="StorageNamingStyle.SnakeCase"/> on
        /// PostgreSQL and <see cref="StorageNamingStyle.PascalCase"/> elsewhere; pass
        /// <c>HeadlessStorageNaming.ForProvider(Database.ProviderName)</c> to derive it.
        /// </param>
        /// <returns>The same <see cref="ModelBuilder"/> instance for chaining.</returns>
        /// <remarks>On SQL Server, explicitly map <see cref="FeatureValueRecord.Name"/>,
        /// <see cref="FeatureValueRecord.ProviderName"/>, <see cref="FeatureValueRecord.ProviderKey"/>,
        /// <see cref="FeatureValueScope.ProviderName"/>, <see cref="FeatureValueScope.ProviderKey"/>,
        /// <see cref="FeatureDefinitionRecord.GroupName"/>, <see cref="FeatureDefinitionRecord.Name"/>, and
        /// <see cref="FeatureGroupDefinitionRecord.Name"/> with the <c>Latin1_General_100_BIN2</c> collation when using
        /// this overload.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
        public ModelBuilder ConfigureHeadlessFeatures(FeaturesStorageOptions options, StorageNamingStyle style)
        {
            Argument.IsNotNull(modelBuilder);
            Argument.IsNotNull(options);

            modelBuilder.ApplyConfiguration(new FeatureValueRecordConfiguration(options, style));
            modelBuilder.ApplyConfiguration(new FeatureValueScopeConfiguration(options, style));
            modelBuilder.ApplyConfiguration(new FeatureDefinitionRecordConfiguration(options, style));
            modelBuilder.ApplyConfiguration(new FeatureGroupDefinitionRecordConfiguration(options, style));

            return modelBuilder;
        }
    }
}
