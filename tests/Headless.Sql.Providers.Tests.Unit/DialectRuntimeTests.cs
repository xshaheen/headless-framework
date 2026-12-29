// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;
using NpgsqlTypes;

namespace Tests;

public sealed class DialectRuntimeTests : TestBase
{
    [Fact]
    public void should_name_identifiers_in_each_engines_convention()
    {
        PostgreSqlDialect.Instance.Name("PK_FencingLeases").Should().Be("pk_fencing_leases");
        PostgreSqlDialect.Instance.Name("TakeoverCount").Should().Be("takeover_count");
        SqlServerDialect.Instance.Name("PK_FencingLeases").Should().Be("PK_FencingLeases");
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(1, false)]
    public void should_classify_a_busy_or_locked_sqlite_error_as_a_busy_schema_lock(int errorCode, bool busy)
    {
        var error = new SqliteException("error", errorCode);

        SqliteSchemaDialect.Instance.IsLockBusy(error).Should().Be(busy);
        SqliteSchemaDialect.Instance.IsLockBusy(new InvalidOperationException("wrapped", error)).Should().Be(busy);
    }

    [Fact]
    public void should_never_report_a_busy_schema_lock_where_the_lock_statement_does_not_wait()
    {
        var error = new SqliteException("database is locked", 5);

        PostgreSqlSchemaDialect.Instance.IsLockBusy(error).Should().BeFalse();
        SqlServerSchemaDialect.Instance.IsLockBusy(error).Should().BeFalse();
    }

    [Fact]
    public void should_quote_and_escape_identifiers()
    {
        PostgreSqlDialect.Instance.Qualify("headless", "a\"b").Should().Be("\"headless\".\"a\"\"b\"");
        SqlServerDialect.Instance.Qualify("headless", "a]b").Should().Be("[headless].[a]]b]");
    }

    [Fact]
    public void should_draw_a_sequence_value_in_each_engines_syntax()
    {
        PostgreSqlDialect.Instance.NextSequenceValue("\"s\".\"q'x\"").Should().Be("nextval('\"s\".\"q''x\"')");
        SqlServerDialect.Instance.NextSequenceValue("[s].[q]").Should().Be("NEXT VALUE FOR [s].[q]");
    }

    [Fact]
    public void should_compare_keysets_as_tuples()
    {
        PostgreSqlDialect.Instance.KeysetAfter(["a", "b"], ["A", "B"]).Should().Be("(a, b) > (@A, @B)");
        SqlServerDialect.Instance.KeysetAfter(["a", "b"], ["A", "B"]).Should().Be("((a > @A) OR (a = @A AND b > @B))");
    }

    [Fact]
    public void should_bind_a_postgresql_duration_as_one_interval()
    {
        using var command = new NpgsqlCommand();

        PostgreSqlDialect.Instance.AddDuration(command, "D", TimeSpan.FromDays(3));

        command.Parameters.Should().ContainSingle();
        command.Parameters[0].NpgsqlDbType.Should().Be(NpgsqlDbType.Interval);
        PostgreSqlDialect.Instance.ShiftByDuration("x", "D", subtract: true).Should().Be("x - @D");
    }

    [Fact]
    public void should_bind_a_sql_server_duration_in_parts_no_int_can_overflow()
    {
        using var command = new SqlCommand();
        var duration = TimeSpan.FromDays(400) + TimeSpan.FromSeconds(70) + TimeSpan.FromTicks(15);

        SqlServerDialect.Instance.AddDuration(command, "D", duration);

        command.Parameters["DDays"].Value.Should().Be(400);
        command.Parameters["DSeconds"].Value.Should().Be(70);
        command.Parameters["DNanoseconds"].Value.Should().Be(1500);
        SqlServerDialect.Instance.ShiftByDuration("x", "D").Should().Contain("DATEADD(day, @DDays, x)");
    }

    [Fact]
    public void should_bind_postgresql_instants_in_utc_and_bytes_and_nulls()
    {
        using var command = new NpgsqlCommand();
        var instant = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.FromHours(3));

        PostgreSqlDialect.Instance.AddParameter(command, "T", SqlColumnType.Timestamp, instant);
        PostgreSqlDialect.Instance.AddParameter(command, "B", SqlColumnType.Binary, new ReadOnlyMemory<byte>([1, 2]));
        PostgreSqlDialect.Instance.AddParameter(command, "N", SqlColumnType.Text(10), value: null);
        PostgreSqlDialect.Instance.AddParameter(command, "K", SqlColumnType.KeyText(10), "key");

        ((DateTimeOffset)command.Parameters["T"].Value!).Offset.Should().Be(TimeSpan.Zero);
        ((ReadOnlyMemory<byte>)command.Parameters["B"].Value!).ToArray().Should().Equal(1, 2);
        command.Parameters["N"].Value.Should().Be(DBNull.Value);
        command.Parameters["K"].NpgsqlDbType.Should().Be(NpgsqlDbType.Varchar);
    }

    [Fact]
    public void should_bind_binary_memory_without_copying_its_array_and_copy_only_a_slice()
    {
        using var postgreSql = new NpgsqlCommand();
        using var sqlServer = new SqlCommand();
        using var sqlite = new SqliteCommand();
        byte[] bytes = [1, 2, 3, 4];
        ReadOnlyMemory<byte> slice = bytes.AsMemory(1, 2);
        var dialects = new (ISqlDialect Dialect, DbCommand Command)[]
        {
            (PostgreSqlDialect.Instance, postgreSql),
            (SqlServerDialect.Instance, sqlServer),
            (SqliteDialect.Instance, sqlite),
        };

        foreach (var (dialect, command) in dialects)
        {
            dialect.AddParameter(command, "Whole", SqlColumnType.Binary, new ReadOnlyMemory<byte>(bytes));
            dialect.AddParameter(command, "Slice", SqlColumnType.Binary, slice);
        }

        // PostgreSQL keeps the memory itself; Npgsql writes it, slice or not, without a copy.
        postgreSql.Parameters["Whole"].Value.Should().Be(new ReadOnlyMemory<byte>(bytes));
        postgreSql.Parameters["Slice"].Value.Should().Be(slice);

        foreach (var command in new DbCommand[] { sqlServer, sqlite })
        {
            command.Parameters["Whole"].Value.Should().BeSameAs(bytes);
            command.Parameters["Slice"].Value.Should().BeOfType<byte[]>().Which.Should().Equal(2, 3);
        }
    }

    [Fact]
    public void should_size_sql_server_text_parameters_to_their_columns()
    {
        using var command = new SqlCommand();

        SqlServerDialect.Instance.AddParameter(command, "K", SqlColumnType.KeyText(64), "key");
        SqlServerDialect.Instance.AddParameter(command, "B", SqlColumnType.Binary, new ReadOnlyMemory<byte>([1]));
        SqlServerDialect.Instance.AddParameter(command, "I", SqlColumnType.Int64, 5L);

        command.Parameters["K"].Size.Should().Be(64);
        command.Parameters["B"].Size.Should().Be(-1);
        command.Parameters["B"].Value.Should().BeEquivalentTo(new byte[] { 1 });
    }

    [Fact]
    public void should_type_every_column_kind_for_each_engine()
    {
        using var pg = new NpgsqlCommand();
        using var ss = new SqlCommand();
        var kinds = new (SqlColumnType Type, object Value, NpgsqlDbType Pg, System.Data.SqlDbType Ss)[]
        {
            (SqlColumnType.KeyText(8), "k", NpgsqlDbType.Varchar, System.Data.SqlDbType.NVarChar),
            (SqlColumnType.Text(8), "t", NpgsqlDbType.Varchar, System.Data.SqlDbType.NVarChar),
            (SqlColumnType.Int16, (short)1, NpgsqlDbType.Smallint, System.Data.SqlDbType.SmallInt),
            (SqlColumnType.Int32, 1, NpgsqlDbType.Integer, System.Data.SqlDbType.Int),
            (SqlColumnType.Int64, 1L, NpgsqlDbType.Bigint, System.Data.SqlDbType.BigInt),
            (
                SqlColumnType.Timestamp,
                DateTimeOffset.UnixEpoch,
                NpgsqlDbType.TimestampTz,
                System.Data.SqlDbType.DateTimeOffset
            ),
            (SqlColumnType.Binary, new byte[] { 1 }, NpgsqlDbType.Bytea, System.Data.SqlDbType.VarBinary),
            (SqlColumnType.Guid, Guid.Empty, NpgsqlDbType.Uuid, System.Data.SqlDbType.UniqueIdentifier),
            (SqlColumnType.Boolean, true, NpgsqlDbType.Boolean, System.Data.SqlDbType.Bit),
            (SqlColumnType.Json, "{}", NpgsqlDbType.Jsonb, System.Data.SqlDbType.NVarChar),
        };

        for (var i = 0; i < kinds.Length; i++)
        {
            var name = "P" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            PostgreSqlDialect.Instance.AddParameter(pg, name, kinds[i].Type, kinds[i].Value);
            SqlServerDialect.Instance.AddParameter(ss, name, kinds[i].Type, kinds[i].Value);

            pg.Parameters[name].NpgsqlDbType.Should().Be(kinds[i].Pg);
            ss.Parameters[name].SqlDbType.Should().Be(kinds[i].Ss);
        }

        SqlServerDialect.Instance.AddParameter(ss, "Null", SqlColumnType.Int32, value: null);
        ss.Parameters["Null"].Value.Should().Be(DBNull.Value);
        var unknown = new SqlColumnType((SqlColumnKind)99);
        FluentActions
            .Invoking(() => SqlServerDialect.Instance.AddParameter(ss, "X", unknown, 1))
            .Should()
            .Throw<ArgumentOutOfRangeException>();
        FluentActions
            .Invoking(() => PostgreSqlDialect.Instance.AddParameter(pg, "X", unknown, 1))
            .Should()
            .Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_bind_a_postgresql_list_as_a_typed_array_with_utc_instants()
    {
        using var command = new NpgsqlCommand();
        var instant = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.FromHours(3));

        PostgreSqlDialect.Instance.AddListParameter(command, "Keys", SqlColumnType.KeyText(8), new[] { "a", "b" });
        PostgreSqlDialect.Instance.AddListParameter(command, "At", SqlColumnType.Timestamp, new[] { instant });

        command.Parameters["Keys"].Value.Should().BeOfType<string[]>();
        command.Parameters["Keys"].Value.Should().BeEquivalentTo(new[] { "a", "b" });
        ((DateTimeOffset[])command.Parameters["At"].Value!)[0].Offset.Should().Be(TimeSpan.Zero);
        FluentActions
            .Invoking(() =>
                PostgreSqlDialect.Instance.AddListParameter(command, "B", SqlColumnType.Binary, new[] { new byte[1] })
            )
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_bind_a_sql_server_list_as_one_json_array()
    {
        using var command = new SqlCommand();

        SqlServerDialect.Instance.AddListParameter(command, "Ids", SqlColumnType.Int64, new[] { 1L, 2L });

        command.Parameters["Ids"].SqlDbType.Should().Be(System.Data.SqlDbType.NVarChar);
        command.Parameters["Ids"].Size.Should().Be(-1);
        command.Parameters["Ids"].Value.Should().Be("[1,2]");
        FluentActions
            .Invoking(() =>
                SqlServerDialect.Instance.AddListParameter(command, "B", SqlColumnType.Binary, new[] { new byte[1] })
            )
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_create_a_list_parameter_without_a_command()
    {
        var ids = new[] { Guid.Empty };

        var pg = PostgreSqlDialect.Instance.CreateListParameter("Ids", SqlColumnType.Guid, ids);
        var ss = SqlServerDialect.Instance.CreateListParameter("Ids", SqlColumnType.Guid, ids);

        pg.Should().BeOfType<NpgsqlParameter>().Which.Value.Should().BeEquivalentTo(ids);
        ss.Should().BeOfType<SqlParameter>().Which.Value.Should().Be("[\"00000000-0000-0000-0000-000000000000\"]");
        FluentActions
            .Invoking(() => SqlServerDialect.Instance.CreateListParameter("J", SqlColumnType.Json, new[] { "{}" }))
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_refuse_malformed_tuple_lists_on_both_engines()
    {
        ISqlDialect[] dialects = [PostgreSqlDialect.Instance, SqlServerDialect.Instance];
        SqlColumnType[] pair = [SqlColumnType.KeyText(8), SqlColumnType.Int64];

        foreach (var dialect in dialects)
        {
            FluentActions
                .Invoking(() => dialect.InTuples(["a"], "p", [SqlColumnType.Int64]))
                .Should()
                .Throw<ArgumentException>();
            FluentActions
                .Invoking(() => dialect.InTuples(["a", "b"], "p", [SqlColumnType.Int64]))
                .Should()
                .Throw<ArgumentException>();
            FluentActions
                .Invoking(() => dialect.InTuples(["a", "b"], "p", [SqlColumnType.Int64, SqlColumnType.Json]))
                .Should()
                .Throw<ArgumentException>();
            FluentActions
                .Invoking(() =>
                    dialect.CreateTupleListParameters(
                        "p",
                        pair,
                        [
                            ["a"],
                        ]
                    )
                )
                .Should()
                .Throw<ArgumentException>();
            FluentActions
                .Invoking(() =>
                    dialect.CreateTupleListParameters(
                        "p",
                        pair,
                        [
                            ["a", null!],
                        ]
                    )
                )
                .Should()
                .Throw<ArgumentException>();
        }

        PostgreSqlDialect
            .Instance.CreateTupleListParameters(
                "p",
                pair,
                [
                    ["a", 1L],
                ]
            )
            .Should()
            .HaveCount(2);
        SqlServerDialect
            .Instance.CreateTupleListParameters(
                "p",
                pair,
                [
                    ["a", 1L],
                ]
            )
            .Should()
            .ContainSingle();
    }

    [Fact]
    public void should_expose_each_engines_provider_types()
    {
        PostgreSqlDialect.Instance.ConnectionType.Should().Be<NpgsqlConnection>();
        PostgreSqlDialect.Instance.TransactionType.Should().Be<NpgsqlTransaction>();
        SqlServerDialect.Instance.ConnectionType.Should().Be<SqlConnection>();
        SqlServerDialect.Instance.TransactionType.Should().Be<SqlTransaction>();
        PostgreSqlDialect.Instance.DisplayName.Should().Be("PostgreSQL");
        SqlServerDialect.Instance.DisplayName.Should().Be("SQL Server");
    }

    [Theory]
    [InlineData("40P01", SqlErrorKind.Deadlock)]
    [InlineData("40001", SqlErrorKind.SerializationConflict)]
    [InlineData("23505", SqlErrorKind.UniqueViolation)]
    [InlineData("42P07", SqlErrorKind.DuplicateObject)]
    [InlineData("55P03", SqlErrorKind.LockTimeout)]
    [InlineData("25P02", SqlErrorKind.TransactionAborted)]
    [InlineData("22021", SqlErrorKind.None)]
    public void should_classify_postgresql_errors_by_sqlstate(string sqlState, SqlErrorKind expected)
    {
        var error = new PostgresException("boom", "ERROR", "ERROR", sqlState);

        PostgreSqlDialect.Instance.Classify(error).Should().Be(expected);
    }

    [Theory]
    [InlineData(new[] { 2627 }, SqlErrorKind.UniqueViolation)]
    [InlineData(new[] { 2601 }, SqlErrorKind.UniqueViolation)]
    [InlineData(new[] { 1205 }, SqlErrorKind.Deadlock)]
    [InlineData(new[] { 51003 }, SqlErrorKind.Deadlock)]
    [InlineData(new[] { 3960 }, SqlErrorKind.SerializationConflict)]
    [InlineData(new[] { 1222 }, SqlErrorKind.LockTimeout)]
    [InlineData(new[] { 51001 }, SqlErrorKind.LockTimeout)]
    [InlineData(new[] { 51002 }, SqlErrorKind.None)]
    [InlineData(new[] { 51000 }, SqlErrorKind.None)]
    [InlineData(new[] { 8152 }, SqlErrorKind.None)]
    [InlineData(new[] { 8152, 2627 }, SqlErrorKind.UniqueViolation)] // a duplicate key behind an unclassified error
    [InlineData(new[] { 1205, 2627 }, SqlErrorKind.Deadlock)] // the first error still decides when it is classified
    public void should_classify_sql_server_errors_by_number(int[] numbers, SqlErrorKind expected)
    {
        SqlServerDialect.Instance.Classify(SqlClientExceptions.Create(numbers)).Should().Be(expected);
    }

    [Theory]
    [InlineData(51003, true)]
    [InlineData(51001, true)]
    [InlineData(51002, false)]
    [InlineData(51000, false)]
    public void should_classify_application_lock_deadlock_and_timeout_as_transient_and_cancel_or_refusal_as_permanent(
        int number,
        bool expectedTransient
    )
    {
        var exception = SqlClientExceptions.Create(number);

        RelationalTransientFaults.IsTransient(exception, AbortToken).Should().Be(expectedTransient);
    }

    [Fact]
    public void should_reject_null_list_and_tuple_parameters_on_every_dialect()
    {
        ISqlDialect[] dialects = [PostgreSqlDialect.Instance, SqlServerDialect.Instance, SqliteDialect.Instance];
        SqlColumnType[] pair = [SqlColumnType.KeyText(8), SqlColumnType.Int64];

        foreach (var dialect in dialects)
        {
            FluentActions
                .Invoking(() =>
                    dialect.CreateListParameter("Keys", SqlColumnType.KeyText(64), (IReadOnlyCollection<string>)null!)
                )
                .Should()
                .Throw<ArgumentNullException>()
                .WithParameterName("values");

            FluentActions
                .Invoking(() => dialect.CreateTupleListParameters("p", pair, null!))
                .Should()
                .Throw<ArgumentNullException>()
                .WithParameterName("rows");

            FluentActions
                .Invoking(() =>
                    dialect.CreateTupleListParameters(
                        "p",
                        [SqlColumnType.Int64],
                        [
                            [1L],
                        ]
                    )
                )
                .Should()
                .Throw<ArgumentException>()
                .WithParameterName("elementTypes");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_blank_connection_string_in_every_provider_connection_factory(string? connectionString)
    {
        FluentActions
            .Invoking(() => new NpgsqlConnectionFactory(connectionString!))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(connectionString));
        FluentActions
            .Invoking(() => new SqlServerConnectionFactory(connectionString!))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(connectionString));
        FluentActions
            .Invoking(() => new SqliteConnectionFactory(connectionString!))
            .Should()
            .Throw<ArgumentException>()
            .WithParameterName(nameof(connectionString));
    }

    [Fact]
    public void should_resolve_symlinks_in_sqlite_schema_dialect_database_identity()
    {
        var root = Path.Combine(Path.GetTempPath(), $"headless-sql-identity-{Guid.NewGuid():N}");
        var realDir = Path.Combine(root, "real");
        var linkDir = Path.Combine(root, "link");
        Directory.CreateDirectory(realDir);

        try
        {
            Directory.CreateSymbolicLink(linkDir, realDir);

            using var viaReal = new SqliteConnection($"Data Source={Path.Combine(realDir, "app.db")}");
            using var viaLink = new SqliteConnection($"Data Source={Path.Combine(linkDir, "app.db")}");

            var realIdentity = SqliteSchemaDialect.Instance.DatabaseIdentity(viaReal);
            var linkIdentity = SqliteSchemaDialect.Instance.DatabaseIdentity(viaLink);

            linkIdentity.Should().Be(realIdentity);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void should_classify_foreign_exceptions_as_none()
    {
        PostgreSqlDialect.Instance.Classify(new InvalidOperationException()).Should().Be(SqlErrorKind.None);
        SqlServerDialect.Instance.Classify(new InvalidOperationException()).Should().Be(SqlErrorKind.None);
    }

    [Fact]
    public void should_create_each_engines_connection()
    {
        using var pg = PostgreSqlDialect.Instance.CreateConnection("Host=localhost;Database=d");
        using var ss = SqlServerDialect.Instance.CreateConnection("Server=localhost;Database=d");

        pg.Should().BeOfType<NpgsqlConnection>();
        ss.Should().BeOfType<SqlConnection>();
        PostgreSqlDialect.Instance.TimestampPrecision.Should().Be(TimeSpan.FromMicroseconds(1));
        SqlServerDialect.Instance.TimestampPrecision.Should().Be(TimeSpan.FromTicks(1));
    }

    [Fact]
    public void should_render_json_text_and_localized_pick_expressions_for_each_dialect()
    {
        PostgreSqlDialect.Instance.JsonText("\"name\"", "k").Should().Be("jsonb_extract_path_text(\"name\", @k)");
        SqlServerDialect
            .Instance.JsonText("[Name]", "k")
            .Should()
            .Be(
                "JSON_VALUE([Name], N'$.\"' + REPLACE(STRING_ESCAPE(@k, 'json') COLLATE Latin1_General_100_BIN2, N'\\/', N'/') + N'\"')"
            );
        SqliteDialect
            .Instance.JsonText("\"name\"", "k")
            .Should()
            .Be("json_extract(\"name\", '$.\"' || replace(replace(@k, '\\', '\\\\'), '\"', '\\\"') || '\"')");

        PostgreSqlDialect
            .Instance.LocalizedPick("\"name\"", "loc", "ar-EG", "en")
            .Should()
            .Be(
                "COALESCE(jsonb_extract_path_text(\"name\", @loc_0), jsonb_extract_path_text(\"name\", @loc_1), jsonb_extract_path_text(\"name\", @loc_2))"
            );
        PostgreSqlDialect
            .Instance.LocalizedPick("\"name\"", "loc", "en")
            .Should()
            .Be("jsonb_extract_path_text(\"name\", @loc_0)");

        using var cmd = new NpgsqlCommand();
        PostgreSqlDialect.Instance.AddLocalizedPickParameters(cmd, "loc", "ar-eg", "EN");
        cmd.Parameters.Should().HaveCount(3);
        cmd.Parameters[0].Value.Should().Be("ar-EG");
        cmd.Parameters[1].Value.Should().Be("ar");
        cmd.Parameters[2].Value.Should().Be("en");
    }

    [Fact]
    public void should_bind_list_and_tuple_parameters_across_all_listable_column_kinds()
    {
        var guid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var instant = new DateTimeOffset(2026, 12, 29, 5, 30, 0, TimeSpan.FromHours(2));
        const string escapedText = "a\"b\\c\nd";

        SqlColumnType[] types =
        [
            SqlColumnType.KeyText(32),
            SqlColumnType.Text(32),
            SqlColumnType.Int16,
            SqlColumnType.Int32,
            SqlColumnType.Int64,
            SqlColumnType.Timestamp,
            SqlColumnType.Guid,
            SqlColumnType.Boolean,
        ];
        IReadOnlyList<IReadOnlyList<object>> rows =
        [
            [escapedText, "v", (short)7, 42, 99L, instant, guid, true],
        ];

        // PostgreSQL typed arrays
        var pgParams = PostgreSqlDialect.Instance.CreateTupleListParameters("p", types, rows);
        pgParams.Should().HaveCount(8);
        pgParams[0].Value.Should().BeOfType<string[]>().Which.Should().Equal(escapedText);
        pgParams[1].Value.Should().BeOfType<string[]>().Which.Should().Equal("v");
        pgParams[2].Value.Should().BeOfType<short[]>().Which.Should().Equal((short)7);
        pgParams[3].Value.Should().BeOfType<int[]>().Which.Should().Equal(42);
        pgParams[4].Value.Should().BeOfType<long[]>().Which.Should().Equal(99L);
        pgParams[5].Value.Should().BeOfType<DateTimeOffset[]>().Which.Should().Equal(instant.ToUniversalTime());
        ((DateTimeOffset[])pgParams[5].Value!)[0].Offset.Should().Be(TimeSpan.Zero);
        pgParams[6].Value.Should().BeOfType<Guid[]>().Which.Should().Equal(guid);
        pgParams[7].Value.Should().BeOfType<bool[]>().Which.Should().Equal(true);

        // SQL Server Utf8JsonWriter output
        var ssTuple = SqlServerDialect
            .Instance.CreateTupleListParameters("p", types, rows)
            .Should()
            .ContainSingle()
            .Subject;
        using (var doc = System.Text.Json.JsonDocument.Parse((string)ssTuple.Value!))
        {
            var row = doc.RootElement.EnumerateArray().Should().ContainSingle().Subject;
            row[0].GetString().Should().Be(escapedText);
            row[1].GetString().Should().Be("v");
            row[2].GetInt16().Should().Be(7);
            row[3].GetInt32().Should().Be(42);
            row[4].GetInt64().Should().Be(99L);
            row[5].GetDateTimeOffset().Should().Be(instant);
            row[6].GetGuid().Should().Be(guid);
            row[7].GetBoolean().Should().BeTrue();
        }

        using (
            var textDoc = System.Text.Json.JsonDocument.Parse(
                (string)SqlServerDialect.Instance.CreateListParameter("s", SqlColumnType.Text(32), [escapedText]).Value!
            )
        )
        {
            textDoc.RootElement.EnumerateArray().Should().ContainSingle().Which.GetString().Should().Be(escapedText);
        }
        SqlServerDialect.Instance.CreateListParameter("i16", SqlColumnType.Int16, [(short)7]).Value.Should().Be("[7]");
        SqlServerDialect.Instance.CreateListParameter("i32", SqlColumnType.Int32, [42]).Value.Should().Be("[42]");
        SqlServerDialect
            .Instance.CreateListParameter("b", SqlColumnType.Boolean, [true, false])
            .Value.Should()
            .Be("[true,false]");
        using var tsDoc = System.Text.Json.JsonDocument.Parse(
            (string)SqlServerDialect.Instance.CreateListParameter("ts", SqlColumnType.Timestamp, [instant]).Value!
        );
        tsDoc.RootElement[0].GetDateTimeOffset().Should().Be(instant);

        // Null elements serialize as JSON null and unsupported CLR element types throw ArgumentException.
        SqlServerDialect
            .Instance.CreateListParameter("nullable", SqlColumnType.Text(32), new string?[] { "a", null, "b" })
            .Value.Should()
            .Be("[\"a\",null,\"b\"]");

        FluentActions
            .Invoking(() =>
                SqlServerDialect.Instance.CreateListParameter("bad", SqlColumnType.Text(32), [new object()])
            )
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_classify_real_sql_server_and_sqlite_driver_exceptions_via_registered_aot_inspectors()
    {
        // Trigger both provider assemblies' module initializers and verify the reflection-free inspectors actually
        // registered (rather than passing through the reflection fallback).
        _ = SqlServerDialect.Instance;
        _ = SqliteDialect.Instance;

        SqlServerTransientFaults.HasRegisteredInspector.Should().BeTrue();
        SqliteTransientFaults.HasRegisteredErrorCodeReader.Should().BeTrue();

        var sqlBusy = new SqliteException("database is locked", 5);
        var sqlLocked = new SqliteException("table is locked", 6);
        var sqlConstraint = new SqliteException("constraint failed", 19);

        RelationalTransientFaults.IsTransient(sqlBusy, AbortToken).Should().BeTrue();
        RelationalTransientFaults.IsTransient(sqlLocked, AbortToken).Should().BeTrue();
        RelationalTransientFaults.IsTransient(sqlConstraint, AbortToken).Should().BeFalse();

        var sqlDeadlock = SqlClientExceptions.Create(1205);
        var sqlUnique = SqlClientExceptions.Create(2627);
        var sqlTimeout = SqlClientExceptions.CreateWithSeverity(11, -2);
        var sqlConnectionClosing = SqlClientExceptions.CreateWithSeverity(20, 10054);
        var sqlTrailingTimeout = SqlClientExceptions.Create((50000, 16), (-2, 11));
        var sqlTrailingClosing = SqlClientExceptions.Create((50000, 16), (10054, 20));
        var sqlAllMild = SqlClientExceptions.Create((50000, 16), (3960, 16));

        RelationalTransientFaults.IsTransient(sqlDeadlock, AbortToken).Should().BeTrue();
        RelationalTransientFaults.IsTransient(sqlUnique, AbortToken).Should().BeFalse();

        InDoubtCommitFaults.IsInDoubt(sqlTimeout, cancelledBeforeCommit: false).Should().BeTrue();
        InDoubtCommitFaults.IsInDoubt(sqlConnectionClosing, cancelledBeforeCommit: false).Should().BeTrue();
        InDoubtCommitFaults.IsInDoubt(sqlTrailingTimeout, cancelledBeforeCommit: false).Should().BeTrue();
        InDoubtCommitFaults.IsInDoubt(sqlTrailingClosing, cancelledBeforeCommit: false).Should().BeTrue();
        InDoubtCommitFaults.IsInDoubt(sqlAllMild, cancelledBeforeCommit: false).Should().BeFalse();
        InDoubtCommitFaults.IsInDoubt(sqlUnique, cancelledBeforeCommit: false).Should().BeFalse();
    }
}
