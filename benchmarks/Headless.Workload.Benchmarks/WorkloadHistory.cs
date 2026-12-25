// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Benchmarks;

namespace Headless.Workload.Benchmarks;

/// <summary>
/// Fills the message and job tables with finished rows, because an index costs little on an empty table and a missing
/// one costs nothing. Each row copies one the workload itself finished, under a new identity and an older time, so the
/// loader needs no knowledge of the columns a release adds.
/// </summary>
internal static class WorkloadHistory
{
    // Copies up to 300 distinct finished rows round-robin. The two lifecycle columns share one value because a root
    // inbox row's lifecycle is its own incarnation.
    private const string _PostgreSqlCopy = """
        DO $copy$
        DECLARE target regclass; names text; vals text;
        BEGIN
          FOREACH target IN ARRAY ARRAY['headless.messaging_published', 'headless.messaging_received', 'headless.time_jobs']::regclass[]
          LOOP
            SELECT string_agg(quote_ident(attname), ',' ORDER BY attnum),
                   string_agg(CASE
                     WHEN attname = 'id' THEN 'g.id'
                     WHEN attname IN ('generation_incarnation_id', 'lifecycle_id') THEN 'g.incarnation'
                     WHEN attname = 'message_id' THEN 'g.id::text'
                     WHEN attname = 'inbox_key_hash' THEN 'sha256(g.id::text::bytea)'
                     WHEN atttypid = 'timestamptz'::regtype THEN 's.' || quote_ident(attname) || ' - g.age'
                     ELSE 's.' || quote_ident(attname) END, ',' ORDER BY attnum)
              INTO names, vals
              FROM pg_attribute
              WHERE attrelid = target AND attnum > 0 AND NOT attisdropped AND attidentity = '' AND attgenerated = '';
            EXECUTE format(
              'WITH s AS MATERIALIZED (SELECT *, row_number() OVER () AS copy_no FROM %1$s LIMIT 300),
                    g AS MATERIALIZED (SELECT i, gen_random_uuid() AS id, gen_random_uuid() AS incarnation,
                                         random() * interval ''20 hours'' + interval ''10 minutes'' AS age
                                       FROM generate_series(1, %2$s) AS i)
               INSERT INTO %1$s (%3$s) SELECT %4$s FROM g JOIN s ON s.copy_no = g.i %% (SELECT count(*) FROM s) + 1',
              target, {ROWS}, names, vals);
          END LOOP;
        END
        $copy$;
        """;

    // NEWID() in a derived table is evaluated again at each reference, so the new identities are stored first.
    private const string _SqlServerCopy = """
        SELECT TOP ({ROWS}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i, NEWID() AS Id, NEWID() AS Incarnation,
               ABS(CHECKSUM(NEWID()) % 72000) + 600 AS Age
        INTO #g FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;

        DECLARE @table sysname, @names nvarchar(max), @vals nvarchar(max), @sql nvarchar(max);
        DECLARE targets CURSOR LOCAL FAST_FORWARD FOR
          SELECT v.name FROM (VALUES (N'headless.MessagingPublished'), (N'headless.MessagingReceived'), (N'headless.TimeJobs')) AS v(name);
        OPEN targets;
        FETCH NEXT FROM targets INTO @table;
        WHILE @@FETCH_STATUS = 0
        BEGIN
          SELECT @names = STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), ',') WITHIN GROUP (ORDER BY c.column_id),
                 @vals = STRING_AGG(CONVERT(nvarchar(max), CASE
                   WHEN c.name = 'Id' THEN 'g.Id'
                   WHEN c.name IN ('GenerationIncarnationId', 'LifecycleId') THEN 'g.Incarnation'
                   WHEN c.name = 'MessageId' THEN 'CONVERT(nvarchar(36), g.Id)'
                   WHEN c.name = 'InboxKeyHash' THEN 'HASHBYTES(''SHA2_256'', CONVERT(varbinary(16), g.Id))'
                   WHEN y.name IN ('datetimeoffset', 'datetime2') THEN 'DATEADD(second, -g.Age, s.' + QUOTENAME(c.name) + ')'
                   ELSE 's.' + QUOTENAME(c.name) END), ',') WITHIN GROUP (ORDER BY c.column_id)
          FROM sys.columns AS c JOIN sys.types AS y ON y.user_type_id = c.user_type_id
          WHERE c.object_id = OBJECT_ID(@table) AND c.is_identity = 0 AND c.is_computed = 0;
          SET @sql = N'SELECT TOP (300) *, ROW_NUMBER() OVER (ORDER BY Id) AS CopyNo INTO #s FROM ' + @table + N';
            DECLARE @copies int = (SELECT COUNT(*) FROM #s);
            INSERT INTO ' + @table + N' (' + @names + N') SELECT ' + @vals
            + N' FROM #g AS g JOIN #s AS s ON s.CopyNo = g.i % @copies + 1;';
          EXEC sys.sp_executesql @sql;
          FETCH NEXT FROM targets INTO @table;
        END;
        """;

    public static async Task FillAsync(BenchmarkDatabase database, int rows)
    {
        if (rows == 0)
        {
            return;
        }

        var (copy, refresh) =
            database.Provider == BenchmarkEngine.PostgreSql
                ? (_PostgreSqlCopy, "VACUUM (ANALYZE)")
                : (_SqlServerCopy, "EXEC sys.sp_updatestats");
        await ExecuteAsync(
                database,
                copy.Replace("{ROWS}", rows.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            )
            .ConfigureAwait(false);
        await ExecuteAsync(database, refresh).ConfigureAwait(false);
    }

    public static async Task ExecuteAsync(BenchmarkDatabase database, string sql)
    {
        var connection = database.CreateConnection();
        await using var _ = connection.ConfigureAwait(false);
        await connection.OpenAsync().ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var __ = command.ConfigureAwait(false);
#pragma warning disable CA2100 // The text is this benchmark's own, or the operator's --setup-sql for their own throwaway database.
        command.CommandText = sql;
#pragma warning restore CA2100
        // Loading history into every index takes minutes on an emulated SQL Server.
        command.CommandTimeout = 900;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
