// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using AwesomeAssertions;
using Headless.IO;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class XlsxDeterministicOutputTests : TestBase
{
    private static readonly DateTime _FixedEntryTime = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_write_same_bytes_with_fixed_entry_times_when_workbook_is_written_twice(bool seekable)
    {
        await using var provider = _BuildServices();
        var writer = provider.GetRequiredService<IXlsxWorkbookWriter>();
        XlsxRowDefinition[] lines = [XlsxRowDefinition.FromValues(["L-1", 3])];
        var workbook = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition { Name = "Orders", Rows = [XlsxRowDefinition.FromValues(["A-1", 12.5m])] },
                new XlsxWorksheetDefinition { Name = "Lines", AsyncRows = lines.ToAsyncEnumerable() },
            ],
        };

        await _AssertDeterministicAsync(
            stream => writer.WriteAsync(stream, workbook, AbortToken),
            seekable,
            "xl/worksheets/sheet1.xml",
            "xl/worksheets/sheet2.xml"
        );
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task should_write_same_bytes_with_fixed_entry_times_when_flat_xlsx_is_written_twice(
        bool asyncRows,
        bool seekable
    )
    {
        await using var provider = _BuildServices();
        var writer = provider.GetRequiredService<ITabularWriter>();
        TabularColumn[] columns = [new() { Key = "code", Header = "Code" }, new() { Key = "qty", Header = "Qty" }];
        IReadOnlyList<TabularCellValue>[] rows =
        [
            ["A-1", 12.5m],
        ];
        var options = new TabularWriteOptions();

        await _AssertDeterministicAsync(
            stream =>
                asyncRows
                    ? writer.WriteAsync(
                        stream,
                        TabularFormat.Xlsx,
                        columns,
                        rows.ToAsyncEnumerable(),
                        options,
                        AbortToken
                    )
                    : writer.WriteAsync(stream, TabularFormat.Xlsx, columns, rows, options, AbortToken),
            seekable,
            "xl/worksheets/sheet1.xml"
        );
    }

    private static ServiceProvider _BuildServices()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular();
        return services.BuildServiceProvider();
    }

    private static async Task _AssertDeterministicAsync(
        Func<Stream, ValueTask> write,
        bool seekable,
        params string[] worksheetPaths
    )
    {
        await using var first = new MemoryStream();
        await using var second = new MemoryStream();
        await write(seekable ? first : new NonSeekableStream(first));
        await write(seekable ? second : new NonSeekableStream(second));

        second.ToArray().Should().Equal(first.ToArray());

        // Two writes this close can share a wall-clock entry time, so the fixed time is what proves equality later.
        first.Position = 0;
        await using var archive = new ZipArchive(first, ZipArchiveMode.Read);
        archive.Entries.Select(entry => entry.FullName).Should().Contain(worksheetPaths);
        archive.Entries.Should().OnlyContain(entry => entry.LastWriteTime.DateTime == _FixedEntryTime);
    }
}
