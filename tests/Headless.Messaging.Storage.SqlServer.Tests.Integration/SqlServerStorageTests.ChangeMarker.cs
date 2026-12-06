// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Tests;

public partial class SqlServerStorageTests
{
    protected override async Task<DbTransaction?> BeginStorageTransactionAsync(CancellationToken cancellationToken)
    {
#pragma warning disable CA2000 // False positive: the caller owns the connection through the returned transaction and disposes it.
        var connection = new SqlConnection(fixture.ConnectionString);
#pragma warning restore CA2000
        await connection.OpenAsync(cancellationToken);

        return await connection.BeginTransactionAsync(cancellationToken);
    }

    protected override async Task SetChangeMarkerAsync(
        bool published,
        Guid storageId,
        DateTimeOffset marker,
        CancellationToken cancellationToken
    )
    {
        var table = published ? "MessagingPublished" : "MessagingReceived";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"UPDATE headless.{table} SET ChangedAt=@Marker WHERE Id=@Id;",
                new { Marker = marker.ToUniversalTime(), Id = storageId },
                cancellationToken: cancellationToken
            )
        );
    }

    [Fact]
    public override Task should_return_a_row_committed_late_inside_the_overlap_window() =>
        base.should_return_a_row_committed_late_inside_the_overlap_window();
}
