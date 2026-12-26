// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions;
using Headless.Blobs;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class TabularBlobExportServiceTests : TestBase
{
    [Fact]
    public async Task should_split_blob_export_into_parts_repeating_headers_and_mint_presigned_urls()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.SweepInterval = null);
        });

        await using var sp = services.BuildServiceProvider();
        var exporter = sp.GetRequiredService<ITabularBlobExportService>();
        var reader = sp.GetRequiredService<ITabularReader>();

        TabularColumn[] columns = [new() { Key = "sku", Header = "SKU" }, new() { Key = "price", Header = "Price" }];

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows()
        {
            for (var i = 1; i <= 5; i++)
            {
                yield return [$"SKU-{i}", i * 10m];
            }

            await Task.CompletedTask;
        }

        var result = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "catalog/items",
                Format = TabularFormat.Csv,
                MaxRowsPerPart = 2,
                PresignedDownloadExpiry = TimeSpan.FromMinutes(15),
                DownloadFileName = "items.csv",
            },
            columns,
            rows(),
            AbortToken
        );

        result.Format.Should().Be(TabularFormat.Csv);
        result.TotalRows.Should().Be(5);
        result.Parts.Should().HaveCount(3);
        result.Parts[0].RowCount.Should().Be(2);
        result.Parts[1].RowCount.Should().Be(2);
        result.Parts[2].RowCount.Should().Be(1);

        // Every part must have a valid SHA-256, presigned URL, and repeated header row.
        foreach (var part in result.Parts)
        {
            part.ContentSha256.Should().HaveLength(64);
            part.DownloadUrl.Should().NotBeNull();
            await using var dl = await blobs.OpenReadStreamAsync(part.Location, AbortToken);
            dl.Should().NotBeNull();
            await using var rr = await reader.OpenAsync(dl!.Stream, TabularFormat.Csv, cancellationToken: AbortToken);
            rr.Headers.Should().Equal("SKU", "Price");
        }
    }

    [Fact]
    public async Task should_export_single_xlsx_blob_when_no_split_limit_is_set()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.SweepInterval = null);
        });

        await using var sp = services.BuildServiceProvider();
        var exporter = sp.GetRequiredService<ITabularBlobExportService>();
        var reader = sp.GetRequiredService<ITabularReader>();

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows()
        {
            yield return ["A", 1];
            yield return ["B", 2];
            await Task.CompletedTask;
        }

        var result = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "single/report",
                Format = TabularFormat.Xlsx,
            },
            [new TabularColumn { Key = "k", Header = "Key" }, new TabularColumn { Key = "v", Header = "Value" }],
            rows(),
            AbortToken
        );

        result.Parts.Should().ContainSingle();
        result.Parts[0].Location.Path.Should().Be("single/report.xlsx");
        result.TotalRows.Should().Be(2);

        await using var dl = await blobs.OpenReadStreamAsync(result.Parts[0].Location, AbortToken);
        await using var rr = await reader.OpenAsync(dl!.Stream, TabularFormat.Xlsx, cancellationToken: AbortToken);
        rr.Headers.Should().Equal("Key", "Value");
    }
}
