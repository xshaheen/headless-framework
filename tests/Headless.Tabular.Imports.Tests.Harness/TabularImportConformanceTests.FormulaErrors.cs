// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using Headless.Tabular;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public abstract partial class TabularImportConformanceTests<TFixture>
{
    [Fact]
    public async Task should_count_a_formula_error_row_once_and_keep_it_from_the_handler_across_a_resume()
    {
        var (sp, _, state) = await _CreateHostAsync(chunkSize: 2, leaseDuration: TimeSpan.FromMinutes(2));
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        // Rows 3 and 7 hold formula errors: row 3 two of them, and row 7 ends the sheet.
        await using var content = new MemoryStream(
            await _BuildProductWorkbookAsync(
                sp,
                _ProductRow(2, "F1", "1.00")
                    + _ProductRow(3, null, null)
                    + _ProductRow(4, "F3", "3.00")
                    + _ProductRow(5, "F4", "4.00")
                    + _ProductRow(6, "F5", "5.00")
                    + _ProductRow(7, "F6", null)
            )
        );
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Xlsx,
                FileName = "formula-errors.xlsx",
                Content = content,
            },
            AbortToken
        );

        var preview = await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        preview.Run.Progress.TotalRows.Should().Be(6);
        preview.Run.Progress.PreviewNewCount.Should().Be(4);
        preview.Run.Progress.PreviewInvalidCount.Should().Be(2);
        preview
            .Errors.Select(static e => (e.RowNumber, e.Column))
            .Should()
            .Equal((3, "sku"), (3, "price"), (7, "price"));
        preview.SampleRows.Where(static r => r.Outcome == TabularRowOutcome.Invalid).Should().HaveCount(2);

        var request = new TabularImportConfirmRequest
        {
            ExpectedContentSha256 = staged.ContentSha256,
            Mode = TabularConfirmMode.Inline,
        };
        var blocked = () => pipeline.ConfirmAsync(staged.ImportId, request, AbortToken).AsTask();
        (await blocked.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularImportsErrors.Codes.TabularImportHasInvalidRows);

        state.FailOnChunkNumber = 2;
        var crashed = () => _ConfirmInlineAsync(pipeline, staged);
        await crashed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Simulated crash*");
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Progress.LastCommittedRow.Should().Be(3);

        state.FailOnChunkNumber = null;
        await Fixture.AdvanceStoreClockAsync(staged.TenantId, staged.ImportId, TimeSpan.FromMinutes(5), AbortToken);
        var resumed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        resumed.Status.Should().Be(TabularImportStatus.Completed);
        resumed.Progress.LastCommittedRow.Should().Be(7);
        resumed.Progress.CommittedNewCount.Should().Be(4);
        resumed.Progress.CommittedInvalidCount.Should().Be(2);
        state.CommittedSkus.Should().Equal("F1", "F3", "F4", "F5");

        var results = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        results
            .Items.Should()
            .Equal(
                new TabularImportRowResult
                {
                    RowNumber = 3,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "sku",
                    Code = TabularErrors.Codes.TabularFormulaError,
                },
                new TabularImportRowResult
                {
                    RowNumber = 3,
                    IssueIndex = 1,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = TabularErrors.Codes.TabularFormulaError,
                },
                new TabularImportRowResult
                {
                    RowNumber = 7,
                    IssueIndex = 0,
                    Outcome = TabularRowOutcome.Invalid,
                    Column = "price",
                    Code = TabularErrors.Codes.TabularFormulaError,
                }
            );
    }

    [Fact]
    public async Task should_keep_a_row_past_the_error_budget_invalid_and_from_the_handler()
    {
        var (sp, _, state) = await _CreateHostAsync();
        await using var _ = sp;
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        ((TabularReader)sp.GetRequiredService<ITabularReader>()).DetailedFormulaErrorBudget = 1;

        // Row 2 spends the budget, so row 3 lists only the first of its two error cells.
        await using var content = new MemoryStream(
            await _BuildProductWorkbookAsync(
                sp,
                _ProductRow(2, null, null) + _ProductRow(3, null, null) + _ProductRow(4, "F3", "3.00")
            )
        );
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "catalog.products",
                Format = TabularFormat.Xlsx,
                FileName = "formula-errors.xlsx",
                Content = content,
            },
            AbortToken
        );

        var preview = await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        preview.Run.Progress.PreviewInvalidCount.Should().Be(2);
        preview.Run.Progress.PreviewNewCount.Should().Be(1);
        // Only the reader produces this code, so a handler that saw row 3 would report its own instead.
        preview
            .Errors.Select(static e => (e.RowNumber, e.Column, e.Code))
            .Should()
            .Equal(
                (2, "sku", TabularErrors.Codes.TabularFormulaError),
                (2, "price", TabularErrors.Codes.TabularFormulaError),
                (3, "sku", TabularErrors.Codes.TabularFormulaError)
            );

        var confirmed = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Inline,
                AllowInvalidRows = true,
            },
            AbortToken
        );

        confirmed.Run.Progress.CommittedInvalidCount.Should().Be(2);
        state.CommittedSkus.Should().Equal("F3");
        var results = await inspector.ListRowResultsAsync(staged.ImportId, cancellationToken: AbortToken);
        results
            .Items.Select(static r => (r.RowNumber, r.IssueIndex, r.Column, r.Code))
            .Should()
            .Equal(
                (2, 0, "sku", TabularErrors.Codes.TabularFormulaError),
                (2, 1, "price", TabularErrors.Codes.TabularFormulaError),
                (3, 0, "sku", TabularErrors.Codes.TabularFormulaError)
            );
    }

    // A null argument writes that cell as a formula error.
    private static string _ProductRow(int number, string? sku, string? price)
    {
        static string cell(string reference, string? value) =>
            value is null
                ? $"""<c r="{reference}" t="e"><v>#N/A</v></c>"""
                : $"""<c r="{reference}" t="inlineStr"><is><t>{value}</t></is></c>""";

        return $"""<row r="{number}">{cell($"A{number}", sku)}{cell($"B{number}", price)}</row>""";
    }

    // The framework writer emits no formula errors, so its sheet is replaced with a hand-written one.
    private async Task<byte[]> _BuildProductWorkbookAsync(IServiceProvider services, string dataRows)
    {
        using var buffer = new MemoryStream();
        await services
            .GetRequiredService<ITabularWriter>()
            .WriteAsync(
                buffer,
                TabularFormat.Xlsx,
                [
                    new TabularColumn { Key = "sku", Header = "sku" },
                    new TabularColumn { Key = "price", Header = "price" },
                ],
                [],
                cancellationToken: AbortToken
            );

        using var archive = new MemoryStream();
        archive.Write(buffer.ToArray());
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
            using var sheet = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
            var header =
                """<row r="1"><c r="A1" t="inlineStr"><is><t>sku</t></is></c><c r="B1" t="inlineStr"><is><t>price</t></is></c></row>""";
            sheet.Write(
                Encoding.UTF8.GetBytes(
                    $"""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>{header}{dataRows}</sheetData></worksheet>"""
                )
            );
        }

        return archive.ToArray();
    }
}
