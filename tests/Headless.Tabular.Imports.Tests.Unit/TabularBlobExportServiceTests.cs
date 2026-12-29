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

    [Fact]
    public async Task should_delete_already_uploaded_parts_when_multi_part_enumeration_or_presigning_fails()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.SweepInterval = null);
        });

        await using var sp = services.BuildServiceProvider();
        var exporter = sp.GetRequiredService<ITabularBlobExportService>();
        TabularColumn[] columns = [new() { Key = "k", Header = "Key" }];

        // 1. Multi-part enumeration throws after parts 1 and 2 have already been uploaded.
        // Also verify a failed cleanup delete on part 1 does not skip deleting part 2 or mask the original failure.
        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> failingMultiPartRows()
        {
            yield return ["R1"];
            yield return ["R2"];
            yield return ["R3"];
            yield return ["R4"];
            yield return ["R5"];
            await Task.Yield();
            throw new IOException("Source enumeration failed.");
        }

        blobs.ShouldFailDelete = static loc => loc.Path.EndsWith("-part-0001.csv", StringComparison.Ordinal);

        var actEnumFail = () =>
            exporter
                .ExportToBlobsAsync(
                    new TabularBlobExportRequest
                    {
                        Container = "exports",
                        PathPrefix = "cleanup/multi",
                        Format = TabularFormat.Csv,
                        MaxRowsPerPart = 2,
                    },
                    columns,
                    failingMultiPartRows(),
                    AbortToken
                )
                .AsTask();

        await actEnumFail.Should().ThrowAsync<IOException>().WithMessage("*Source enumeration failed*");
        (await blobs.ExistsAsync(new BlobLocation("exports", "cleanup/multi-part-0001.csv"), AbortToken))
            .Should()
            .BeTrue();
        (await blobs.ExistsAsync(new BlobLocation("exports", "cleanup/multi-part-0002.csv"), AbortToken))
            .Should()
            .BeFalse();
        blobs.ShouldFailDelete = null;

        // 2. Single-part presigning throws after upload succeeded.
        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> singlePartRows()
        {
            yield return ["S1"];
            await Task.CompletedTask;
        }

        blobs.FailPresign = true;
        var actPresignFail = () =>
            exporter
                .ExportToBlobsAsync(
                    new TabularBlobExportRequest
                    {
                        Container = "exports",
                        PathPrefix = "cleanup/single",
                        Format = TabularFormat.Csv,
                        PresignedDownloadExpiry = TimeSpan.FromMinutes(10),
                    },
                    columns,
                    singlePartRows(),
                    AbortToken
                )
                .AsTask();

        await actPresignFail.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Presign failed*");
        (await blobs.ExistsAsync(new BlobLocation("exports", "cleanup/single.csv"), AbortToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData("exports", "/", null)]
    [InlineData("exports", "///", null)]
    [InlineData("exports", "/abs/path", null)]
    [InlineData("exports", "../escape", null)]
    [InlineData("exports", "valid/prefix", "bad\r\nname.csv")]
    [InlineData("exports", "valid/prefix", "report.csv\r\n")]
    [InlineData("exports", "valid/prefix", "dir/report.csv")]
    [InlineData("exports", "valid/prefix", ".csv")]
    public async Task should_reject_invalid_export_prefix_or_download_file_name_before_enumerating_rows(
        string container,
        string pathPrefix,
        string? downloadFileName
    )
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
        TabularColumn[] columns = [new() { Key = "k", Header = "Key" }];

        var enumerated = false;
        async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> trackedRows()
        {
            enumerated = true;
            yield return ["A"];
            await Task.CompletedTask;
        }

        var actSingle = () =>
            exporter
                .ExportToBlobsAsync(
                    new TabularBlobExportRequest
                    {
                        Container = container,
                        PathPrefix = pathPrefix,
                        Format = TabularFormat.Csv,
                        PresignedDownloadExpiry = TimeSpan.FromMinutes(5),
                        DownloadFileName = downloadFileName,
                    },
                    columns,
                    trackedRows(),
                    AbortToken
                )
                .AsTask();

        await actSingle.Should().ThrowAsync<ArgumentException>();
        enumerated.Should().BeFalse();

        var actMulti = () =>
            exporter
                .ExportToBlobsAsync(
                    new TabularBlobExportRequest
                    {
                        Container = container,
                        PathPrefix = pathPrefix,
                        Format = TabularFormat.Csv,
                        MaxRowsPerPart = 10,
                        PresignedDownloadExpiry = TimeSpan.FromMinutes(5),
                        DownloadFileName = downloadFileName,
                    },
                    columns,
                    trackedRows(),
                    AbortToken
                )
                .AsTask();

        await actMulti.Should().ThrowAsync<ArgumentException>();
        enumerated.Should().BeFalse();
    }

    [Fact]
    public async Task should_strip_matching_extension_in_multi_part_blob_paths()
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
        TabularColumn[] columns = [new() { Key = "k", Header = "Key" }];

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows()
        {
            yield return ["R1"];
            yield return ["R2"];
            yield return ["R3"];
            await Task.CompletedTask;
        }

        var csvResult = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "exports/report.csv",
                Format = TabularFormat.Csv,
                MaxRowsPerPart = 2,
            },
            columns,
            rows(),
            AbortToken
        );

        csvResult
            .Parts.Select(static p => p.Location.Path)
            .Should()
            .Equal("exports/report-part-0001.csv", "exports/report-part-0002.csv");

        var upperCsvResult = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "exports/report.CSV",
                Format = TabularFormat.Csv,
                MaxRowsPerPart = 10,
            },
            columns,
            rows(),
            AbortToken
        );

        upperCsvResult.Parts.Select(static p => p.Location.Path).Should().Equal("exports/report-part-0001.csv");

        var xlsxResult = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "exports/report.xlsx",
                Format = TabularFormat.Xlsx,
                MaxRowsPerPart = 10,
            },
            columns,
            rows(),
            AbortToken
        );

        xlsxResult.Parts.Select(static p => p.Location.Path).Should().Equal("exports/report-part-0001.xlsx");

        // A different extension in the prefix is not the format's extension and stays intact.
        var mismatchedExtResult = await exporter.ExportToBlobsAsync(
            new TabularBlobExportRequest
            {
                Container = "exports",
                PathPrefix = "exports/report.csv",
                Format = TabularFormat.Xlsx,
                MaxRowsPerPart = 10,
            },
            columns,
            rows(),
            AbortToken
        );

        mismatchedExtResult
            .Parts.Select(static p => p.Location.Path)
            .Should()
            .Equal("exports/report.csv-part-0001.xlsx");
    }
}
