// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Tabular;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

[Collection<SqlServerTabularFixture>]
public sealed class SqlServerTabularConformanceTests(SqlServerTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerTabularFixture>(fixture)
{
    [Fact]
    public async Task should_seek_filtered_retention_index_in_sql_server_query_plan()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(tabular => Fixture.ConfigureTabular(tabular));
        await using var sp = services.BuildServiceProvider();
        await new SchemaRunner(sp.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);

        await using var connection = (SqlConnection)Fixture.CreateConnection();
        await connection.OpenAsync(AbortToken);

        var table = $"[{HeadlessStorageDefaults.Schema}].[TabularImportRuns]";
        var completed = (short)TabularImportStatus.Completed;
        var failed = (short)TabularImportStatus.Failed;
        var expired = (short)TabularImportStatus.Expired;
        var cancelled = (short)TabularImportStatus.Cancelled;
        var active = (short)RowLeaseState.Active;

        await using (var xmlOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await xmlOn.ExecuteNonQueryAsync(AbortToken);
        }

        string? planXml = null;
        try
        {
            await using var query = new SqlCommand(
                $"""
                DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
                SELECT [TenantId], [ImportId], [BlobContainer], [BlobPath], [BlobDeleted], [UpdatedAt]
                FROM {table} WITH (READCOMMITTED, FORCESEEK)
                WHERE [Status] IN ({completed}, {failed}, {expired}, {cancelled})
                  AND [LeaseState] <> {active}
                  AND [UpdatedAt] <= DATEADD(day, -7, @now)
                ORDER BY [UpdatedAt] ASC, [TenantId] ASC, [ImportId] ASC
                OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY;
                """,
                connection
            );

            await using var reader = await query.ExecuteReaderAsync(AbortToken);
            do
            {
                while (await reader.ReadAsync(AbortToken))
                {
                    if (
                        reader.FieldCount == 1
                        && reader.GetValue(0) is string xml
                        && xml.Contains("ShowPlanXML", StringComparison.Ordinal)
                    )
                    {
                        planXml = xml;
                    }
                }
            } while (await reader.NextResultAsync(AbortToken));
        }
        finally
        {
            await using var xmlOff = new SqlCommand("SET STATISTICS XML OFF;", connection);
            await xmlOff.ExecuteNonQueryAsync(CancellationToken.None);
        }

        planXml.Should().NotBeNull();
        planXml.Should().Contain("IX_TabularImportRuns_Retention").And.Contain("Index Seek");
    }
}

[Collection<SqlServerRcsiTabularFixture>]
public sealed class SqlServerRcsiTabularConformanceTests(SqlServerRcsiTabularFixture fixture)
    : TabularImportConformanceTests<SqlServerRcsiTabularFixture>(fixture);
