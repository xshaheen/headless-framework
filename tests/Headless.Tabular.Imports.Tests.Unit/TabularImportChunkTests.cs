// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Blobs;
using Headless.Tabular;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class TabularImportChunkTests : TestBase
{
    [Fact]
    public async Task should_move_a_row_between_counts_and_results_when_reported()
    {
        TabularImportCheckpoint? seen = null;
        await _ImportAsync("A\nB\nC\n", (chunk, _, _) =>
        {
            chunk.Report(2, TabularRowOutcome.Invalid, "item:first");
            chunk.Report(2, TabularRowOutcome.Skip, "item:last");
            chunk.Report(3, TabularRowOutcome.Update);
            seen = chunk.Checkpoint;
            return ValueTask.CompletedTask;
        });

        seen!.DeltaNewCount.Should().Be(1);
        seen.DeltaUpdateCount.Should().Be(1);
        seen.DeltaSkipCount.Should().Be(1);
        seen.DeltaInvalidCount.Should().Be(0);
        seen.RowResults.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Skip,
                    Code = "item:last",
                }
            );
    }

    [Fact]
    public async Task should_append_multiple_column_issues_for_same_row_and_count_row_once()
    {
        TabularImportCheckpoint? seen = null;
        await _ImportAsync("A\nB\n", (chunk, _, _) =>
        {
            chunk.Report(2, TabularRowOutcome.Invalid, "import:invalid", "national_id");
            chunk.Report(2, TabularRowOutcome.Invalid, "import:invalid", "phone");
            seen = chunk.Checkpoint;
            return ValueTask.CompletedTask;
        });

        seen!.DeltaNewCount.Should().Be(1);
        seen.DeltaInvalidCount.Should().Be(1);
        seen.RowResults.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "national_id",
                    Code = "import:invalid",
                },
                new TabularImportRowResult
                {
                    RowNumber = 2,
                    IssueIndex = 1,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "phone",
                    Code = "import:invalid",
                }
            );
    }

    [Fact]
    public async Task should_refuse_invalid_column_values_in_report()
    {
        await _ImportAsync("A\n", (chunk, _, _) =>
        {
            var blankCol = () => chunk.Report(2, TabularRowOutcome.Invalid, "item:bad", " ");
            blankCol.Should().Throw<ArgumentException>().WithParameterName("column");

            var longCol = () =>
                chunk.Report(
                    2,
                    TabularRowOutcome.Invalid,
                    "item:bad",
                    new string('c', TabularImportFieldLimits.RowResultColumnMaxLength + 1)
                );
            longCol.Should().Throw<ArgumentException>().WithParameterName("column");

            var nulCol = () => chunk.Report(2, TabularRowOutcome.Invalid, "item:bad", "col\0name");
            nulCol.Should().Throw<ArgumentException>().WithParameterName("column");

            var surrogateCol = () => chunk.Report(2, TabularRowOutcome.Invalid, "item:bad", "col\uD800name");
            surrogateCol.Should().Throw<ArgumentException>().WithParameterName("column");

            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public async Task should_return_to_the_classified_checkpoint_when_reports_are_cleared()
    {
        await _ImportAsync("A\n", (chunk, _, _) =>
        {
            var classified = chunk.Checkpoint;
            chunk.Report(2, TabularRowOutcome.Invalid, "item:refused");
            chunk.Checkpoint.Should().NotBe(classified);

            chunk.ClearReports();

            chunk.Checkpoint.Should().BeSameAs(classified);
            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public async Task should_refuse_a_report_for_an_unknown_row_or_an_unusable_code()
    {
        await _ImportAsync("A\n", (chunk, _, _) =>
        {
            var unknownRow = () => chunk.Report(3, TabularRowOutcome.Skip);
            unknownRow.Should().Throw<ArgumentException>().WithParameterName("rowNumber");

            var blankCode = () => chunk.Report(2, TabularRowOutcome.Skip, " ");
            blankCode.Should().Throw<ArgumentException>().WithParameterName("code");

            var longCode = () => chunk.Report(2, TabularRowOutcome.Skip, new string('c', 129));
            longCode.Should().Throw<ArgumentException>().WithParameterName("code");

            var undefinedOutcome = () => chunk.Report(2, default);
            undefinedOutcome.Should().Throw<ArgumentException>();
            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public async Task should_refuse_nul_and_unpaired_surrogate_codes_in_report()
    {
        await _ImportAsync("A\n", (chunk, _, _) =>
        {
            var nulCode = () => chunk.Report(2, TabularRowOutcome.Invalid, "err\0code");
            nulCode.Should().Throw<ArgumentException>().WithParameterName("code");

            var loneHigh = () => chunk.Report(2, TabularRowOutcome.Invalid, "err\uD800code");
            loneHigh.Should().Throw<ArgumentException>().WithParameterName("code");

            var loneLow = () => chunk.Report(2, TabularRowOutcome.Invalid, "err\uDC00code");
            loneLow.Should().Throw<ArgumentException>().WithParameterName("code");

            // A valid surrogate pair is portable UTF-8 and stays accepted.
            chunk.Report(2, TabularRowOutcome.Invalid, "err:\U0001F600");
            chunk.Checkpoint.RowResults.Should().ContainSingle(static r => r.Code == "err:\U0001F600");

            return ValueTask.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_fail_the_confirm_when_a_row_is_reported_after_the_checkpoint_commit(
        bool throughUnitReceiver,
        bool clearFirst
    )
    {
        var act = () => _ImportAsync("A\n", async (chunk, factory, cancellationToken) =>
            {
                await factory.RunAsync(
                    async (unit, _) =>
                    {
                        await (
                            throughUnitReceiver
                                ? unit.Tabular.RecordChunkCheckpointAsync(chunk.Checkpoint, cancellationToken)
                                : chunk.CommitCheckpointAsync(unit, cancellationToken)
                        );
                    },
                    cancellationToken
                );

                if (clearFirst)
                {
                    chunk.ClearReports();
                }

                chunk.Report(2, TabularRowOutcome.Invalid, "item:late");
            });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*before CommitCheckpointAsync*");
    }

    [Fact]
    public async Task should_store_only_the_last_attempt_when_a_replayed_block_clears_its_reports()
    {
        var run = await _ImportAsync("A\nB\n", async (chunk, factory, cancellationToken) =>
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                await factory.RunAsync(
                    async (unit, ct) =>
                    {
                        chunk.ClearReports();
                        chunk.Report(attempt + 1, TabularRowOutcome.Invalid, "item:refused");
                        await chunk.CommitCheckpointAsync(unit, ct);

                        if (attempt == 1)
                        {
                            await unit.RollbackAsync();
                        }
                    },
                    cancellationToken
                );
            }
        });

        run.Progress.CommittedInvalidCount.Should().Be(1);
        run.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_split_a_run_of_malformed_rows_into_chunks()
    {
        var sizes = new List<int>();
        var run = await _ImportAsync(
            "A\n\"b\"x\n\"c\"x\n\"d\"x\n\"e\"x\nF\n",
            (chunk, _, _) =>
            {
                sizes.Add(chunk.Rows.Count + chunk.Checkpoint.RowResults.Count);
                return ValueTask.CompletedTask;
            },
            chunkSize: 2
        );

        sizes.Should().Equal(2, 2, 2);
        run.Progress.CommittedInvalidCount.Should().Be(4);
        run.Progress.LastCommittedRow.Should().Be(7);
    }

    [Fact]
    public async Task should_name_add_headless_tabular_imports_when_unit_tabular_is_accessed_without_registration()
    {
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        await factory.RunAsync(
            (unit, ct) =>
            {
                _ = ct;
                var act = () => _ = unit.Tabular;
                act.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessTabularImports*");
                return Task.CompletedTask;
            },
            AbortToken
        );
    }

    [Fact]
    public async Task should_exclude_rows_classified_as_invalid_from_chunk_rows_while_counting_them()
    {
        var seenRows = new List<TabularImportRowMatch<string>>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        services.AddSingleton<CommitChunk>(
            (chunk, _, _) =>
            {
                seenRows.AddRange(chunk.Rows);
                return ValueTask.CompletedTask;
            }
        );
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<ClassifyingInvalidHandler, string>("scripted");
        });
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<ITabularImportPipeline>();
        var inspector = provider.GetRequiredService<ITabularImportInspector>();

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("name\nOK\nBAD\nSKIP\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "scripted",
                Format = TabularFormat.Csv,
                FileName = "classified-invalid.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest { ExpectedContentSha256 = staged.ContentSha256, AllowInvalidRows = true },
            AbortToken
        );

        seenRows
            .Select(static r => (r.MatchKey, r.Outcome))
            .Should()
            .Equal(("OK", TabularRowOutcome.New), ("SKIP", TabularRowOutcome.Skip));
        confirmed.Run.Progress.CommittedNewCount.Should().Be(1);
        confirmed.Run.Progress.CommittedSkipCount.Should().Be(1);
        confirmed.Run.Progress.CommittedInvalidCount.Should().Be(1);

        var rowResults = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        rowResults
            .Items.Should()
            .Equal(
                new TabularImportRowResult { RowNumber = 3, Outcome = TabularRowOutcome.Invalid },
                new TabularImportRowResult { RowNumber = 4, Outcome = TabularRowOutcome.Skip }
            );
    }

    [Fact]
    public async Task should_prevent_retry_when_commit_checkpoint_runs_on_a_non_owned_unit_of_work()
    {
        bool? retryPrevented = null;
        string? preventedReason = null;

        await _ImportAsync("A\n", async (chunk, factory, cancellationToken) =>
        {
            await using var unit = factory.Enlist(new NonOwnedResource());
            await chunk.CommitCheckpointAsync(unit, cancellationToken);
            retryPrevented = unit.IsRetryPrevented;
            preventedReason = unit.RetryPreventedReason;
            await unit.CompleteAsync(cancellationToken);
        });

        retryPrevented.Should().BeTrue();
        preventedReason.Should().NotBeNullOrWhiteSpace();
    }

    private sealed class NonOwnedResource : IUnitOfWorkResource
    {
        public bool IsOwned => false;
        public bool IsTransactionCompleted => false;

        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ClassifyingInvalidHandler(CommitChunk commit, IUnitOfWorkFactory unitOfWorkFactory)
        : ITabularImportHandler<string>
    {
        public string ImportType => "scripted";

        public ValueTask<TabularImportValidationResult<string>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var name = row.GetString("name")!;
            return ValueTask.FromResult(TabularImportValidationResult<string>.Valid(name, name));
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<string>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(
                    static r => r.MatchKey,
                    static r =>
                        string.Equals(r.MatchKey, "BAD", StringComparison.Ordinal) ? TabularRowOutcome.Invalid
                        : string.Equals(r.MatchKey, "SKIP", StringComparison.Ordinal) ? TabularRowOutcome.Skip
                        : TabularRowOutcome.New,
                    StringComparer.Ordinal
                )
            );

        public ValueTask CommitChunkAsync(TabularImportChunk<string> chunk, CancellationToken cancellationToken) =>
            commit(chunk, unitOfWorkFactory, cancellationToken);
    }

    private async Task<TabularImportRun> _ImportAsync(string rows, CommitChunk commit, int chunkSize = 500)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        services.AddSingleton(commit);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.ChunkSize = chunkSize;
            });
            tabular.AddImportHandler<ScriptedHandler, string>("scripted");
        });
        await using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<ITabularImportPipeline>();

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("name\n" + rows));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "scripted",
                Format = TabularFormat.Csv,
                FileName = "rows.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest { ExpectedContentSha256 = staged.ContentSha256, AllowInvalidRows = true },
            AbortToken
        );

        return confirmed.Run;
    }

    private delegate ValueTask CommitChunk(
        TabularImportChunk<string> chunk,
        IUnitOfWorkFactory unitOfWorkFactory,
        CancellationToken cancellationToken
    );

    private sealed class ScriptedHandler(CommitChunk commit, IUnitOfWorkFactory unitOfWorkFactory)
        : ITabularImportHandler<string>
    {
        public string ImportType => "scripted";

        public ValueTask<TabularImportValidationResult<string>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var name = row.GetString("name")!;
            return ValueTask.FromResult(TabularImportValidationResult<string>.Valid(name, name));
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<string>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(static r => r.MatchKey, static _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );

        public ValueTask CommitChunkAsync(TabularImportChunk<string> chunk, CancellationToken cancellationToken) =>
            commit(chunk, unitOfWorkFactory, cancellationToken);
    }
}
