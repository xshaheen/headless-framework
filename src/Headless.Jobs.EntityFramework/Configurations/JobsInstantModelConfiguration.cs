// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs;

internal static class JobsInstantModelConfiguration
{
    /// <summary>
    /// Gives every column mapped with <see cref="JobsInstantConverter"/> its SQLite form when the context runs on SQLite.
    /// Runs last on every path that builds a Jobs model: the entity configurations a consumer applies by hand do not
    /// receive the provider.
    /// </summary>
    internal static void Configure(ModelBuilder builder, DbContext context)
    {
        if (!string.Equals(context.Database.ProviderName, JobsSqlDialects.Sqlite, StringComparison.Ordinal))
        {
            return;
        }

        var converter = new JobsSqliteInstantConverter();

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetDeclaredProperties())
            {
                if (property.GetValueConverter() is JobsInstantConverter)
                {
                    property.SetValueConverter(converter);

                    if (string.Equals(property.Name, nameof(BaseJobEntity.ChangedAt), StringComparison.Ordinal))
                    {
                        property.SetDefaultValueSql(JobsChangeMarker.SqliteInsertDefaultSql);
                    }
                }
            }
        }
    }
}
