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
            chunk.Report(1, TabularRowOutcome.Invalid, "item:first");
            chunk.Report(1, TabularRowOutcome.Skip, "item:last");
            chunk.Report(2, TabularRowOutcome.Update);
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
                    RowNumber = 1,
                    Outcome = TabularRowOutcome.Skip,
                    Code = "item:last",
                }
            );
    }

    [Fact]
    public async Task should_return_to_the_classified_checkpoint_when_reports_are_cleared()
    {
        await _ImportAsync("A\n", (chunk, _, _) =>
        {
            var classified = chunk.Checkpoint;
            chunk.Report(1, TabularRowOutcome.Invalid, "item:refused");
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
            var unknownRow = () => chunk.Report(2, TabularRowOutcome.Skip);
            unknownRow.Should().Throw<ArgumentException>().WithParameterName("rowNumber");

            var blankCode = () => chunk.Report(1, TabularRowOutcome.Skip, " ");
            blankCode.Should().Throw<ArgumentException>().WithParameterName("code");

            var longCode = () => chunk.Report(1, TabularRowOutcome.Skip, new string('c', 129));
            longCode.Should().Throw<ArgumentException>().WithParameterName("code");

            var undefinedOutcome = () => chunk.Report(1, default);
            undefinedOutcome.Should().Throw<ArgumentException>();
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

                chunk.Report(1, TabularRowOutcome.Invalid, "item:late");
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
                        chunk.Report(attempt, TabularRowOutcome.Invalid, "item:refused");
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
        run.Progress.LastCommittedRow.Should().Be(6);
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
