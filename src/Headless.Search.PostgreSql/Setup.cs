// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting.Schema;
using Headless.Search.PostgreSql;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Search;

/// <summary>Chooses PostgreSQL as the search provider.</summary>
public static class SetupSearchPostgreSql
{
    extension(HeadlessSearchSetupBuilder setup)
    {
        /// <summary>
        /// Configures PostgreSQL as the search provider, binding <see cref="PostgreSqlSearchOptions" /> from the
        /// <see cref="PostgreSqlSearchOptions.SectionPath" /> (<c>Headless:Search:PostgreSql</c>) configuration
        /// section when <see cref="IConfiguration" /> is registered in DI, and falling back to the shared connection
        /// registered by <c>AddPostgreSqlSql</c> when <see cref="PostgreSqlSearchOptions.ConnectionString" /> is
        /// left unset.
        /// </summary>
        /// <returns>The setup builder for chaining.</returns>
        /// <remarks>
        /// When neither <c>Headless:Search:PostgreSql</c> nor <c>AddPostgreSqlSql</c> supplies a connection, options
        /// resolution throws <see cref="InvalidOperationException"/> (when the section is absent) or
        /// <see cref="OptionsValidationException"/> naming <c>Headless:Search:PostgreSql:ConnectionString</c> (when
        /// the section is present without a connection string). Chain <see cref="AddArabicSearch" /> or
        /// <see cref="AddSearchFunction" /> to provision SQL normalization functions via <c>resources provision</c>.
        /// </remarks>
        public HeadlessSearchSetupBuilder UsePostgreSql()
        {
            setup.RegisterExtension(new PostgreSqlSearchOptionsExtension());

            return setup;
        }

        /// <summary>Configures PostgreSQL as the search provider using <paramref name="connectionString" />.</summary>
        /// <param name="connectionString">The Npgsql connection string.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Chain <see cref="AddArabicSearch" /> or <see cref="AddSearchFunction" /> to provision SQL normalization
        /// functions via <c>resources provision</c>.
        /// </remarks>
        /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
        public HeadlessSearchSetupBuilder UsePostgreSql(string connectionString)
        {
            Argument.IsNotNullOrWhiteSpace(connectionString);

            return setup.UsePostgreSql(options => options.ConnectionString = connectionString);
        }

        /// <summary>
        /// Configures PostgreSQL as the search provider, binding <see cref="PostgreSqlSearchOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Chain <see cref="AddArabicSearch" /> or <see cref="AddSearchFunction" /> to provision SQL normalization
        /// functions via <c>resources provision</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessSearchSetupBuilder UsePostgreSql(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);

            setup.RegisterExtension(new PostgreSqlSearchOptionsExtension(configuration));

            return setup;
        }

        /// <summary>Configures PostgreSQL as the search provider via <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the provider options.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Chain <see cref="AddArabicSearch" /> or <see cref="AddSearchFunction" /> to provision SQL normalization
        /// functions via <c>resources provision</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSearchSetupBuilder UsePostgreSql(Action<PostgreSqlSearchOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSearchOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Configures PostgreSQL as the search provider via <paramref name="configure" /> with access to the
        /// application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the provider options with service resolution.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <remarks>
        /// Chain <see cref="AddArabicSearch" /> or <see cref="AddSearchFunction" /> to provision SQL normalization
        /// functions via <c>resources provision</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSearchSetupBuilder UsePostgreSql(Action<PostgreSqlSearchOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new PostgreSqlSearchOptionsExtension(configure));

            return setup;
        }

        /// <summary>
        /// Registers the PostgreSQL Arabic search normalization function (<c>ar_norm_v1</c>) as a schema-runner
        /// contribution, created by <c>resources provision</c> and verified at host start.
        /// </summary>
        /// <returns>The builder, to allow chaining.</returns>
        public HeadlessSearchSetupBuilder AddArabicSearch()
        {
            setup.RegisterPostProviderAction(static services =>
                services.AddHeadlessSchemaContribution(static sp =>
                    PostgreSqlArabicSearchSchemaContribution.Create(
                        sp.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value
                    )
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers the PostgreSQL <c>localized_text_v1(jsonb)</c> flatten function as a schema-runner contribution,
        /// created by <c>resources provision</c> and verified at host start. Pair with
        /// <c>HasLocalizedTextSearchKey</c>, <c>HasArabicSearchKey</c>, or <c>HasNormalizedSearchKey</c> over
        /// <c>LocalizedText</c> columns in EF Core.
        /// </summary>
        /// <returns>The builder, to allow chaining.</returns>
        public HeadlessSearchSetupBuilder AddLocalizedTextSearch()
        {
            setup.RegisterPostProviderAction(static services =>
                services.AddHeadlessSchemaContribution(static sp =>
                    PostgreSqlLocalizedTextSearchSchemaContribution.Create(
                        sp.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value
                    )
                )
            );

            return setup;
        }

        /// <summary>
        /// Registers a custom <see cref="SearchRuleSet" /> as an immutable PostgreSQL normalization function provisioned
        /// by <c>resources provision</c> and verified at host start.
        /// </summary>
        /// <param name="feature">The schema-history feature name (for example <c>"LatinSearch"</c>).</param>
        /// <param name="stepVersion">The schema-history step version (for example <c>"1"</c>).</param>
        /// <param name="functionName">The unqualified PostgreSQL function name (for example <c>"latin_norm_v1"</c>).</param>
        /// <param name="rules">The rule set compiled into the SQL function.</param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="feature" /> or <paramref name="stepVersion" /> is blank, or <paramref name="functionName" />
        /// is not a valid PostgreSQL identifier.
        /// </exception>
        /// <exception cref="ArgumentNullException"><paramref name="rules" /> is <see langword="null" />.</exception>
        public HeadlessSearchSetupBuilder AddSearchFunction(
            string feature,
            string stepVersion,
            string functionName,
            SearchRuleSet rules
        )
        {
            Argument.IsNotNullOrWhiteSpace(feature);
            Argument.IsNotNullOrWhiteSpace(stepVersion);
            PostgreSqlSearchFunction.ValidateIdentifier(functionName, nameof(functionName));
            Argument.IsNotNull(rules);

            setup.RegisterPostProviderAction(services =>
                services.AddHeadlessSchemaContribution(sp =>
                    PostgreSqlSearchSchemaContribution.Create(
                        sp.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value,
                        feature,
                        stepVersion,
                        functionName,
                        rules
                    )
                )
            );

            return setup;
        }
    }

    private sealed class PostgreSqlSearchOptionsExtension : ISearchProviderOptionsExtension
    {
        private readonly bool _bindDefaultSection;
        private readonly IConfiguration? _configuration;
        private readonly Action<PostgreSqlSearchOptions>? _configure;
        private readonly Action<PostgreSqlSearchOptions, IServiceProvider>? _configureWithServices;

        public PostgreSqlSearchOptionsExtension()
        {
            _bindDefaultSection = true;
        }

        public PostgreSqlSearchOptionsExtension(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public PostgreSqlSearchOptionsExtension(Action<PostgreSqlSearchOptions> configure)
        {
            _configure = configure;
        }

        public PostgreSqlSearchOptionsExtension(Action<PostgreSqlSearchOptions, IServiceProvider> configure)
        {
            _configureWithServices = configure;
        }

        public void AddServices(IServiceCollection services)
        {
            if (_bindDefaultSection)
            {
                services
                    .AddOptions<PostgreSqlSearchOptions, PostgreSqlSearchOptionsValidator>()
                    .Configure<IServiceProvider>(
                        static (options, sp) =>
                        {
                            var section = sp.GetService<IConfiguration>()
                                ?.GetSection(PostgreSqlSearchOptions.SectionPath);
                            section?.Bind(options);

                            if (options.DataSource is null && string.IsNullOrWhiteSpace(options.ConnectionString))
                            {
                                var hasSharedFactory = sp.GetService<ISqlConnectionFactory>() is not null;
                                if (hasSharedFactory || section is null || !section.Exists())
                                {
                                    var shared = sp.GetPostgreSqlDataSourceOrConnectionString();

                                    if (shared.DataSource is { } dataSource)
                                    {
                                        options.DataSource = dataSource;
                                    }
                                    else
                                    {
                                        options.ConnectionString = shared.ConnectionString!;
                                    }
                                }
                            }
                        }
                    )
                    .TrackConfigurationSection(PostgreSqlSearchOptions.SectionPath);
            }
            else if (_configuration is not null)
            {
                services.Configure<PostgreSqlSearchOptions, PostgreSqlSearchOptionsValidator>(_configuration);
            }
            else if (_configure is not null)
            {
                services.Configure<PostgreSqlSearchOptions, PostgreSqlSearchOptionsValidator>(_configure);
            }
            else
            {
                services.Configure<PostgreSqlSearchOptions, PostgreSqlSearchOptionsValidator>(_configureWithServices);
            }
        }
    }
}
