// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Headless.Tabular.Export;
using Headless.Tabular.Xlsx;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Tabular;

/// <summary>DI registration entry points for the zero-database Headless tabular format and workbook layer.</summary>
[PublicAPI]
public static class SetupHeadlessTabular
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the zero-database tabular format and workbook services (<see cref="ITabularReader" />,
        /// <see cref="ITabularWriter" />, <see cref="ITabularWorkbookReader" />, <see cref="IXlsxWorkbookWriter" />,
        /// and <see cref="ITabularExportService" />) with no blob, database, Jobs, or Messaging dependencies.
        /// </summary>
        public IServiceCollection AddHeadlessTabular(Action<TabularOptions>? configure = null)
        {
            _AddFormatServices(services, configure, configuration: null);
            return services;
        }

        /// <summary>
        /// Registers the zero-database tabular format and workbook services bound from <paramref name="configuration" />.
        /// </summary>
        public IServiceCollection AddHeadlessTabular(IConfiguration configuration)
        {
            Argument.IsNotNull(configuration);
            _AddFormatServices(services, configure: null, configuration);
            return services;
        }
    }

    private static void _AddFormatServices(
        IServiceCollection services,
        Action<TabularOptions>? configure,
        IConfiguration? configuration
    )
    {
        services.AddOptions<TabularOptions, TabularOptionsValidator>();

        if (configuration is not null)
        {
            services.BindOptions<TabularOptions>(configuration);
        }

        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddSingleton<ITabularReader, TabularReader>();
        services.TryAddSingleton<ITabularWriter, TabularWriter>();
        services.TryAddSingleton<ITabularWorkbookReader, XlsxTabularWorkbookReader>();
        services.TryAddSingleton<IXlsxWorkbookWriter, XlsxWorkbookWriter>();
        services.TryAddSingleton<ITabularExportService, TabularExportService>();
    }
}
