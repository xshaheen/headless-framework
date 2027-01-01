// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using AwesomeAssertions;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupTabularTests : TestBase
{
    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.NaN)]
    [InlineData(1.0)]
    [InlineData(0.5)]
    public async Task should_reject_non_finite_or_not_greater_than_one_max_compression_ratio(double ratio)
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular(o => o.Limits.Zip.MaxCompressionRatio = ratio);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TabularOptions>>().Value;

        var ex = act.Should().Throw<OptionsValidationException>().Which;
        ex.Message.Should().Contain("Limits.Zip.MaxCompressionRatio");
    }

    [Fact]
    public async Task should_preserve_nested_property_names_when_tabular_options_validation_fails()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular(o =>
        {
            o.Limits.MaxRows = 0;
            o.Limits.Zip.MaxEntries = 0;
            o.Limits.Zip.MaxCentralDirectoryBytes = 0;
        });
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TabularOptions>>().Value;

        var ex = act.Should().Throw<OptionsValidationException>().Which;
        ex.Message.Should().Contain("Limits.MaxRows");
        ex.Message.Should().Contain("Limits.Zip.MaxEntries");
        ex.Message.Should().Contain("Limits.Zip.MaxCentralDirectoryBytes");
    }

    [Fact]
    public async Task should_reject_invalid_per_open_limits_with_argument_exception_across_all_open_entry_points()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular();
        await using var provider = services.BuildServiceProvider();

        var reader = provider.GetRequiredService<ITabularReader>();
        var workbookReader = provider.GetRequiredService<ITabularWorkbookReader>();
        var workbookWriter = provider.GetRequiredService<IXlsxWorkbookWriter>();

        await using var validXlsx = new MemoryStream();
        await workbookWriter.WriteAsync(
            validXlsx,
            new XlsxWorkbookDocument
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        Rows = [XlsxRowDefinition.FromValues(["Name"]), XlsxRowDefinition.FromValues(["Ada"])],
                    },
                ],
            },
            AbortToken
        );

        TabularLimitsOptions[] invalidLimits =
        [
            new() { Zip = null! },
            new() { MaxBytes = -1 },
            new() { MaxRows = 0 },
            new() { MaxColumns = 0 },
            new() { MaxColumns = 16_385 },
            new() { MaxRecordLength = 0 },
            new() { MaxFieldLength = 0 },
            new() { Zip = new TabularZipLimitsOptions { MaxEntries = 0 } },
            new() { Zip = new TabularZipLimitsOptions { MaxCentralDirectoryBytes = 0 } },
            new() { Zip = new TabularZipLimitsOptions { MaxUncompressedBytes = 0 } },
            new() { Zip = new TabularZipLimitsOptions { MaxCompressionRatio = double.NaN } },
            new() { Zip = new TabularZipLimitsOptions { MaxCompressionRatio = double.PositiveInfinity } },
            new() { Zip = new TabularZipLimitsOptions { RatioThresholdBytes = -1 } },
        ];

        foreach (var limits in invalidLimits)
        {
            // 1. ITabularReader.OpenAsync (CSV)
            await using (var csv = new MemoryStream(Encoding.UTF8.GetBytes("Name\nAda\n")))
            {
                var actCsv = async () =>
                {
                    await using var _ = await reader.OpenAsync(
                        csv,
                        TabularFormat.Csv,
                        new TabularReadOptions { Limits = limits },
                        AbortToken
                    );
                };

                var ex = (await actCsv.Should().ThrowAsync<ArgumentException>()).Which;
                ex.ParamName.Should().Be("readOptions");
            }

            // 2. ITabularReader.OpenAsync (XLSX)
            validXlsx.Position = 0;
            var actXlsx = async () =>
            {
                await using var _ = await reader.OpenAsync(
                    validXlsx,
                    TabularFormat.Xlsx,
                    new TabularReadOptions { Limits = limits },
                    AbortToken
                );
            };

            (await actXlsx.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("readOptions");

            // 3. ITabularWorkbookReader.OpenAsync
            validXlsx.Position = 0;
            var actWorkbook = async () =>
            {
                await using var _ = await workbookReader.OpenAsync(
                    validXlsx,
                    new TabularReadOptions { Limits = limits },
                    AbortToken
                );
            };

            (await actWorkbook.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("readOptions");
        }

        // 4. ITabularWorkbookSession.OpenWorksheetAsync (by name and by index)
        validXlsx.Position = 0;
        await using var session = await workbookReader.OpenAsync(validXlsx, cancellationToken: AbortToken);

        foreach (var limits in invalidLimits)
        {
            var actByName = async () =>
            {
                await using var _ = await session.OpenWorksheetAsync(
                    "Data",
                    new TabularReadOptions { Limits = limits },
                    AbortToken
                );
            };

            (await actByName.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("options");

            var actByIndex = async () =>
            {
                await using var _ = await session.OpenWorksheetAsync(
                    0,
                    new TabularReadOptions { Limits = limits },
                    AbortToken
                );
            };

            (await actByIndex.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("options");
        }

        // Opening the worksheet with default options afterwards still works cleanly.
        await using var sheet = await session.OpenWorksheetAsync("Data", cancellationToken: AbortToken);
        sheet.Headers.Should().Equal("Name");
    }
}
