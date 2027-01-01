// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.IO;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

// GC.GetTotalMemory counts the whole process, so a test that allocates at the same time would change the result.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class XlsxLiveMemoryCollection
{
    public const string Name = "Xlsx live memory";
}

[Collection(XlsxLiveMemoryCollection.Name)]
public sealed class XlsxLiveMemoryTests : TestBase
{
    [Fact]
    public async Task should_stream_100k_rows_to_xlsx_with_flat_live_memory()
    {
        await using var services = new ServiceCollection().AddHeadlessTabular().BuildServiceProvider();
        var reader = services.GetRequiredService<ITabularReader>();
        var writer = services.GetRequiredService<ITabularWriter>();

        TabularColumn[] columns =
        [
            new() { Key = "id", Header = "Id" },
            new() { Key = "date", Header = "Date" },
            new() { Key = "amount", Header = "Amount" },
        ];

        const int totalRows = 100_000;
        var baseDate = new DateOnly(2026, 1, 1);

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> generateRows(DateOnly start, int count)
        {
            var row = new TabularCellValue[3];
            for (var i = 1; i <= count; i++)
            {
                row[0] = i;
                row[1] = start.AddDays(i % 365);
                row[2] = Math.Round(i * 1.25m, 2, MidpointRounding.AwayFromZero);
                yield return row;
            }

            await Task.CompletedTask;
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"headless-tabular-100k-{Guid.NewGuid():N}.xlsx");
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var beforeBytes = GC.GetTotalMemory(forceFullCollection: true);

            await using (
                var fs = new FileStream(
                    tempFile,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    65_536,
                    FileOptions.Asynchronous
                )
            )
            await using (var nonSeekable = new NonSeekableStream(fs))
            {
                await writer.WriteAsync(
                    nonSeekable,
                    TabularFormat.Xlsx,
                    columns,
                    generateRows(baseDate, totalRows),
                    new TabularWriteOptions
                    {
                        Sheet = new TabularSheetOptions
                        {
                            SheetName = "Bulk",
                            RightToLeft = true,
                            DateFormat = "yyyy-mm-dd",
                            DecimalFormat = "0.00",
                        },
                    },
                    AbortToken
                );
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var afterBytes = GC.GetTotalMemory(forceFullCollection: true);

            // Live managed heap growth should remain flat (well under 16 MiB for 100k rows since nothing is buffered).
            (afterBytes - beforeBytes).Should().BeLessThan(16 * 1024 * 1024);

            // Verify all 100,000 rows read back cleanly.
            await using var readStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var rowReader = await reader.OpenAsync(
                readStream,
                TabularFormat.Xlsx,
                new TabularReadOptions
                {
                    Limits = new TabularLimitsOptions
                    {
                        MaxRows = 150_000,
                        Zip = new TabularZipLimitsOptions { MaxCompressionRatio = 200.0 },
                    },
                },
                AbortToken
            );

            var readCount = 0;
            await foreach (var _ in rowReader.ReadRowsAsync(AbortToken))
            {
                readCount++;
            }

            readCount.Should().Be(totalRows);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
