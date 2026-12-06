// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlSearchTests : TestBase
{
    private const string _ConnectionString = "Host=localhost;Database=search;Username=postgres;Password=unused";

    [Fact]
    public void should_set_default_word_similarity_threshold_when_options_are_empty()
    {
        var updated = PostgreSqlSearch.WithWordSimilarityThreshold(_ConnectionString);

        var builder = new NpgsqlConnectionStringBuilder(updated);
        builder.Options.Should().Be("-c pg_trgm.word_similarity_threshold=0.5");
    }

    [Fact]
    public void should_format_threshold_with_invariant_culture_regardless_of_current_culture()
    {
        var previousCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            var updated = PostgreSqlSearch.WithWordSimilarityThreshold(_ConnectionString, threshold: 0.45);

            var builder = new NpgsqlConnectionStringBuilder(updated);
            builder.Options.Should().Be("-c pg_trgm.word_similarity_threshold=0.45");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void should_prepend_threshold_ahead_of_unrelated_options()
    {
        var withOptions = $"{_ConnectionString};Options=-c search_path=app";

        var updated = PostgreSqlSearch.WithWordSimilarityThreshold(withOptions, threshold: 0.5);

        var builder = new NpgsqlConnectionStringBuilder(updated);
        builder.Options.Should().Be("-c pg_trgm.word_similarity_threshold=0.5 -c search_path=app");
    }

    [Theory]
    [InlineData("-c pg_trgm.word_similarity_threshold=0.7")]
    [InlineData("-c search_path=app -c pg_trgm.word_similarity_threshold=0.7")]
    [InlineData("--pg_trgm.word_similarity_threshold=0.65")]
    [InlineData("-c PG_TRGM.WORD_SIMILARITY_THRESHOLD=0.8")]
    public void should_preserve_operator_supplied_threshold_in_options(string existingOptions)
    {
        var withOptions = $"{_ConnectionString};Options={existingOptions}";

        var updated = PostgreSqlSearch.WithWordSimilarityThreshold(withOptions, threshold: 0.5);

        var builder = new NpgsqlConnectionStringBuilder(updated);
        builder.Options.Should().Be(existingOptions);
    }

    [Fact]
    public void should_be_idempotent_when_called_twice()
    {
        var once = PostgreSqlSearch.WithWordSimilarityThreshold(_ConnectionString);
        var twice = PostgreSqlSearch.WithWordSimilarityThreshold(once);

        twice.Should().Be(once);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.5)]
    [InlineData(1.0)]
    public void should_accept_valid_thresholds_in_open_closed_unit_interval(double threshold)
    {
        var updated = PostgreSqlSearch.WithWordSimilarityThreshold(_ConnectionString, threshold);

        var builder = new NpgsqlConnectionStringBuilder(updated);
        builder
            .Options.Should()
            .Be(string.Create(CultureInfo.InvariantCulture, $"-c pg_trgm.word_similarity_threshold={threshold:G}"));
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-0.1d)]
    [InlineData(1.01d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void should_reject_threshold_outside_open_closed_unit_interval(double threshold)
    {
        var act = () => PostgreSqlSearch.WithWordSimilarityThreshold(_ConnectionString, threshold);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(threshold));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_blank_connection_string_for_threshold(string connectionString)
    {
        var act = () => PostgreSqlSearch.WithWordSimilarityThreshold(connectionString);

        act.Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
    }

    [Fact]
    public async Task should_reject_invalid_arguments_for_ensure_ready()
    {
        var nullConnection = () =>
            PostgreSqlSearch.EnsureReadyAsync((DbConnection)null!, cancellationToken: AbortToken);
        var blankConnectionString = () => PostgreSqlSearch.EnsureReadyAsync("  ", cancellationToken: AbortToken);
        var blankSchema = () =>
            PostgreSqlSearch.EnsureReadyAsync(_ConnectionString, schema: "  ", cancellationToken: AbortToken);
        var invalidVersion = () =>
            PostgreSqlSearch.EnsureReadyAsync(
                _ConnectionString,
                version: (ArabicSearchVersion)999,
                cancellationToken: AbortToken
            );
        var nothingEnabled = () =>
            PostgreSqlSearch.EnsureReadyAsync(
                _ConnectionString,
                version: null,
                requireTrigrams: false,
                cancellationToken: AbortToken
            );

        await nullConnection.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");
        await blankConnectionString.Should().ThrowAsync<ArgumentException>().WithParameterName("connectionString");
        await blankSchema.Should().ThrowAsync<ArgumentException>().WithParameterName("schema");
        await invalidVersion.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await nothingEnabled.Should().ThrowAsync<ArgumentException>().WithParameterName("requireTrigrams");
    }

    [Fact]
    public async Task should_open_and_close_a_closed_connection_when_probing_readiness()
    {
        await using var connection = new FakeDbConnection(
            ConnectionState.Closed,
            [
                ["احمد", 5],
            ]
        );

        await PostgreSqlSearch.EnsureReadyAsync(connection, cancellationToken: AbortToken);

        connection.OpenCount.Should().Be(1);
        connection.CloseCount.Should().Be(1);
        connection.State.Should().Be(ConnectionState.Closed);
        connection
            .LastCommandText.Should()
            .Be("SELECT \"headless\".ar_norm_v1('أحمد'), cardinality(show_trgm('محمد'))");
    }

    [Fact]
    public async Task should_probe_only_trigrams_when_version_is_null()
    {
        await using var connection = new FakeDbConnection(
            ConnectionState.Open,
            [
                [5],
            ]
        );

        await PostgreSqlSearch.EnsureReadyAsync(connection, version: null, cancellationToken: AbortToken);

        connection.OpenCount.Should().Be(0);
        connection.CloseCount.Should().Be(0);
        connection.LastCommandText.Should().Be("SELECT cardinality(show_trgm('محمد'))");
    }

    [Fact]
    public async Task should_leave_an_already_open_connection_open_when_probing_readiness()
    {
        await using var connection = new FakeDbConnection(
            ConnectionState.Open,
            [
                ["احمد"],
            ]
        );

        await PostgreSqlSearch.EnsureReadyAsync(
            connection,
            schema: "search",
            requireTrigrams: false,
            cancellationToken: AbortToken
        );

        connection.OpenCount.Should().Be(0);
        connection.CloseCount.Should().Be(0);
        connection.State.Should().Be(ConnectionState.Open);
        connection.LastCommandText.Should().Be("SELECT \"search\".ar_norm_v1('أحمد')");
    }

    [Fact]
    public async Task should_throw_when_probe_returns_no_rows()
    {
        await using var connection = new FakeDbConnection(ConnectionState.Open, []);

        var act = async () => await PostgreSqlSearch.EnsureReadyAsync(connection, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*returned no rows*");
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData(null)]
    public async Task should_throw_when_normalization_function_returns_unexpected_key(string? actual)
    {
        await using var connection = new FakeDbConnection(
            ConnectionState.Open,
            [
                [actual, 5],
            ]
        );

        var act = async () => await PostgreSqlSearch.EnsureReadyAsync(connection, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ar_norm_v1*expected 'احمد'*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task should_throw_naming_lc_ctype_when_trigram_count_is_zero_or_null(object? trigramCount)
    {
        await using var connection = new FakeDbConnection(
            ConnectionState.Open,
            [
                ["احمد", trigramCount],
            ]
        );

        var act = async () => await PostgreSqlSearch.EnsureReadyAsync(connection, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*zero trigrams*LC_CTYPE*");
    }

    private sealed class FakeDbConnection(ConnectionState initialState, IReadOnlyList<object?[]> rows) : DbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCount { get; private set; }

        public int CloseCount { get; private set; }

        public string? LastCommandText { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "fake";

        public override string DataSource => "fake";

        public override string ServerVersion => "17.0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close()
        {
            CloseCount++;
            _state = ConnectionState.Closed;
        }

        public override void Open()
        {
            OpenCount++;
            _state = ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new FakeDbCommand(this, rows);

        private sealed class FakeDbCommand(FakeDbConnection connection, IReadOnlyList<object?[]> rows) : DbCommand
        {
            private readonly FakeParameterCollection _parameters = new();

            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;

            public override int CommandTimeout { get; set; }

            public override CommandType CommandType { get; set; } = CommandType.Text;

            public override bool DesignTimeVisible { get; set; }

            public override UpdateRowSource UpdatedRowSource { get; set; }

            protected override DbConnection? DbConnection { get; set; } = connection;

            protected override DbParameterCollection DbParameterCollection => _parameters;

            protected override DbTransaction? DbTransaction { get; set; }

            public override void Cancel() { }

            public override int ExecuteNonQuery() => throw new NotSupportedException();

            public override object? ExecuteScalar() => throw new NotSupportedException();

            public override void Prepare() { }

            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                connection.LastCommandText = CommandText;

                return new FakeDbDataReader(rows);
            }
        }

        private sealed class FakeParameterCollection : DbParameterCollection
        {
            private readonly List<DbParameter> _items = [];

            public override int Count => _items.Count;

            public override object SyncRoot => this;

            public override int Add(object value)
            {
                _items.Add((DbParameter)value);

                return _items.Count - 1;
            }

            public override void AddRange(Array values)
            {
                foreach (DbParameter p in values)
                {
                    _items.Add(p);
                }
            }

            public override void Clear() => _items.Clear();

            public override bool Contains(object value) => _items.Contains((DbParameter)value);

            public override bool Contains(string value) => false;

            public override void CopyTo(Array array, int index) => throw new NotSupportedException();

            public override IEnumerator GetEnumerator() => _items.GetEnumerator();

            public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);

            public override int IndexOf(string parameterName) => -1;

            public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);

            public override void Remove(object value) => _items.Remove((DbParameter)value);

            public override void RemoveAt(int index) => _items.RemoveAt(index);

            public override void RemoveAt(string parameterName) => throw new NotSupportedException();

            protected override DbParameter GetParameter(int index) => _items[index];

            protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();

            protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

            protected override void SetParameter(string parameterName, DbParameter value) =>
                throw new NotSupportedException();
        }

        private sealed class FakeDbDataReader(IReadOnlyList<object?[]> rows) : DbDataReader
        {
            private int _index = -1;

            public override int FieldCount => _index >= 0 && _index < rows.Count ? rows[_index].Length : 0;

            public override bool HasRows => rows.Count > 0;

            public override bool IsClosed => false;

            public override int RecordsAffected => 0;

            public override int Depth => 0;

            public override object this[int ordinal] => rows[_index][ordinal] ?? DBNull.Value;

            public override object this[string name] => throw new NotSupportedException();

            public override bool Read() => ++_index < rows.Count;

            public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null or DBNull;

            public override string GetString(int ordinal) => (string)rows[_index][ordinal]!;

            public override bool GetBoolean(int ordinal) => (bool)rows[_index][ordinal]!;

            public override object GetValue(int ordinal) => rows[_index][ordinal] ?? DBNull.Value;

            public override byte GetByte(int ordinal) => throw new NotSupportedException();

            public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
                throw new NotSupportedException();

            public override char GetChar(int ordinal) => throw new NotSupportedException();

            public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
                throw new NotSupportedException();

            public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();

            public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

            public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

            public override double GetDouble(int ordinal) => throw new NotSupportedException();

            public override IEnumerator GetEnumerator() => throw new NotSupportedException();

            public override Type GetFieldType(int ordinal) => throw new NotSupportedException();

            public override float GetFloat(int ordinal) => throw new NotSupportedException();

            public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

            public override short GetInt16(int ordinal) => throw new NotSupportedException();

            public override int GetInt32(int ordinal) => throw new NotSupportedException();

            public override long GetInt64(int ordinal) => throw new NotSupportedException();

            public override string GetName(int ordinal) => throw new NotSupportedException();

            public override int GetOrdinal(string name) => throw new NotSupportedException();

            public override int GetValues(object[] values) => throw new NotSupportedException();

            public override bool NextResult() => false;
        }
    }
}
