// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Blobs;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Primitives;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Tests;

public sealed class TabularPipelineAndAdaptersTests : TestBase
{
    [Fact]
    public async Task should_report_row_column_code_and_raw_value_errors_in_preview_and_block_confirm_unless_allowed()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        var csv = "code,qty\nOK-1,5\nBAD-1,not-a-number\n,3\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "items.csv",
                Content = ms,
            },
            AbortToken
        );

        // Without the opt-in, the preview returns no text from the file.
        var withheld = await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        withheld.Errors.Should().HaveCount(2).And.OnlyContain(static e => e.RawValue == null);
        withheld.SampleRows.Should().HaveCount(3).And.OnlyContain(static r => r.Key == null);
        withheld.SampleRows.SelectMany(static r => r.Errors).Should().OnlyContain(static e => e.RawValue == null);

        var preview = await pipeline.PreviewAsync(
            staged.ImportId,
            new TabularImportPreviewRequest { IncludeCellValues = true },
            AbortToken
        );
        preview.SampleRows.Should().ContainSingle(static r => r.Key == "OK-1");
        preview.Run.Progress.PreviewNewCount.Should().Be(1);
        preview.Run.Progress.PreviewInvalidCount.Should().Be(2);
        preview.Errors.Should().HaveCount(2);

        preview.Errors[0].RowNumber.Should().Be(2);
        preview.Errors[0].Column.Should().Be("qty");
        preview.Errors[0].Code.Should().Be("item:invalid_qty");
        preview.Errors[0].RawValue.Should().Be("not-a-number");

        preview.Errors[1].RowNumber.Should().Be(3);
        preview.Errors[1].Column.Should().Be("code");
        preview.Errors[1].Code.Should().Be("item:code_required");

        // Confirm without AllowInvalidRows fails with g:tabular_import_has_invalid_rows.
        var actBlocked = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest { ExpectedContentSha256 = staged.ContentSha256 },
                    AbortToken
                )
                .AsTask();
        var ex = await actBlocked.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportHasInvalidRows);

        // Confirm with AllowInvalidRows succeeds and skips invalid rows cleanly.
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

        confirmed.Run.Status.Should().Be(TabularImportStatus.Completed);
        confirmed.Run.Progress.CommittedNewCount.Should().Be(1);
        confirmed.Run.Progress.CommittedInvalidCount.Should().Be(2);
    }

    [Fact]
    public async Task should_dispatch_confirm_via_jobs_adapter_and_execute_job()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
        });
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.UseJobsConfirm();
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-1,10\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "jobs.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var confirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );

        confirm.NewlyConfirmed.Should().BeTrue();
        confirm.JobId.Should().NotBeNull();
        confirm.Run.Status.Should().Be(TabularImportStatus.Confirming);

        // Run the job directly to prove the job executes ExecuteConfirmAsync cleanly.
        var job = ActivatorUtilities.CreateInstance<TabularImportConfirmJob>(sp);
        await job.ExecuteAsync(
            new JobContext<TabularImportConfirmArgs>(
                new JobContext { FunctionName = "tabular.import-confirm" },
                new TabularImportConfirmArgs(staged.TenantId, staged.ImportId)
            ),
            AbortToken
        );

        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var finalRun = await inspector.GetAsync(staged.ImportId, AbortToken);
        finalRun!.Status.Should().Be(TabularImportStatus.Completed);
        finalRun.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_dispatch_confirm_via_messaging_outbox_adapter()
    {
        var blobs = new InMemoryTestBlobStorage();
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddLogging();
                services.AddSingleton<IBlobStorage>(blobs);
                services.AddHeadlessMessaging(messaging =>
                {
                    messaging.UseInMemory();
                    messaging.UseInMemoryStorage();
                    messaging.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.AddHeadlessTabularImports(tabular =>
                {
                    tabular.UseInMemory();
                    tabular.UseOutboxConfirm();
                    tabular.ConfigureOptions(o => o.SweepInterval = null);
                    tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
                });
            },
            AbortToken
        );

        var pipeline = harness.GetRequiredService<ITabularImportPipeline>();
        var inspector = harness.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nM-1,7\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "outbox.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var confirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Outbox,
            },
            AbortToken
        );

        confirm.NewlyConfirmed.Should().BeTrue();
        confirm.MessageId.Should().NotBeNullOrEmpty();

        var consumed = await harness.WaitForConsumedAsync<TabularImportConfirmArgs>(cancellationToken: AbortToken);
        consumed.Message.Should().BeOfType<TabularImportConfirmArgs>().Which.ImportId.Should().Be(staged.ImportId);

        var completed = await inspector.GetAsync(staged.ImportId, AbortToken);
        completed!.Status.Should().Be(TabularImportStatus.Completed);
        completed.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_the_start_when_outbox_confirm_has_no_messaging()
    {
        // given
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        builder.Services.AddHeadlessTabularImports(tabular => tabular.UseInMemory().UseOutboxConfirm());
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("*AddHeadlessMessaging*");
    }

    [Fact]
    public async Task should_refuse_the_request_when_no_handler_is_registered_for_the_named_import_type()
    {
        // given
        await using var host = _CreateHost(new InMemoryTestBlobStorage(), withHandler: false);
        await using var file = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nM-1,7\n"));
        var pipeline = host.GetRequiredService<ITabularImportPipeline>();

        // when
        var act = async () => await pipeline.StageAsync(_CreateStageRequest(file), AbortToken);

        // then: the request names the type, so the caller can correct it.
        var error = (await act.Should().ThrowAsync<TabularException>()).Which.Error;
        error.Should().BeOfType<InvalidRequestError>();
        error.Code.Should().Be(TabularImportsErrors.Codes.TabularImportHandlerNotFound);
    }

    [Fact]
    public async Task should_fail_as_a_host_fault_when_a_stored_import_has_no_handler_on_this_host()
    {
        // given: two hosts share the ledger and the blobs, and only the first registers the handler.
        var blobs = new InMemoryTestBlobStorage();
        await using var first = _CreateHost(blobs, withHandler: true);
        await using var second = _CreateHost(
            blobs,
            withHandler: false,
            first.GetRequiredService<ITabularImportStore>()
        );
        var firstPipeline = first.GetRequiredService<ITabularImportPipeline>();
        var secondPipeline = second.GetRequiredService<ITabularImportPipeline>();

        await using var file = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nM-1,7\n"));
        var staged = await firstPipeline.StageAsync(_CreateStageRequest(file), AbortToken);

        // when
        var preview = async () => await secondPipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // then: nothing the caller sends can fix the host's setup, so the answer is a 500 and not a refusal.
        await preview.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'items'*");

        await firstPipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        var confirm = async () =>
            await secondPipeline.ConfirmAsync(
                staged.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = staged.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
        await confirm.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'items'*");
    }

    private static ServiceProvider _CreateHost(
        IBlobStorage blobs,
        bool withHandler,
        ITabularImportStore? sharedStore = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);

            if (withHandler)
            {
                tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
            }
        });

        if (sharedStore is not null)
        {
            services.AddSingleton(sharedStore);
        }

        return services.BuildServiceProvider();
    }

    private static TabularImportStageRequest _CreateStageRequest(Stream content)
    {
        return new TabularImportStageRequest
        {
            ImportType = "items",
            Format = TabularFormat.Csv,
            FileName = "items.csv",
            Content = content,
        };
    }

    [Fact]
    public void should_localize_tabular_errors_in_en_ar_and_ar_eg()
    {
        var savedUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var en = TabularErrors.TabularInvalidEncoding();

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            var ar = TabularErrors.TabularInvalidEncoding();

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar-EG");
            var arEg = TabularErrors.TabularInvalidEncoding();

            en.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
            ar.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
            arEg.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);

            en.Message.Should().Contain("UTF-8");
            ar.Message.Should().NotBe(en.Message);
            arEg.Message.Should().NotBe(ar.Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = savedUi;
        }
    }

    [Fact]
    public void should_enforce_single_storage_provider_and_validate_options()
    {
        var noProvider = new ServiceCollection();
        var actNone = () => noProvider.AddHeadlessTabularImports(_ => { });
        actNone.Should().Throw<InvalidOperationException>().WithMessage("*requires exactly one storage provider*");

        var doubleProvider = new ServiceCollection();
        var actDouble = () =>
            doubleProvider.AddHeadlessTabularImports(tabular =>
            {
                tabular.UseInMemory();
                tabular.UseInMemory();
            });
        actDouble.Should().Throw<InvalidOperationException>().WithMessage("*Multiple storage providers*");

        var invalidOptions = new ServiceCollection();
        invalidOptions.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.ChunkSize = 0);
        });
        using var sp = invalidOptions.BuildServiceProvider();
        var actOpt = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
        actOpt.Should().Throw<OptionsValidationException>();
    }

    private sealed record SimpleItem(string Code, int Quantity);

    private sealed class SimpleItemHandler : ITabularImportHandler<SimpleItem>
    {
        public string ImportType => "items";

        public ValueTask<TabularImportValidationResult<SimpleItem>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var code = row.GetString("code");
            if (string.IsNullOrWhiteSpace(code))
            {
                return ValueTask.FromResult(
                    TabularImportValidationResult<SimpleItem>.Invalid(
                        new TabularRowError
                        {
                            RowNumber = row.RowNumber,
                            Column = "code",
                            Code = "item:code_required",
                            Message = "Code is required.",
                            RawValue = code,
                        }
                    )
                );
            }

            var qtyRaw = row.GetString("qty");
            if (!int.TryParse(qtyRaw, NumberStyles.Integer, culture, out var qty) || qty < 0)
            {
                return ValueTask.FromResult(
                    TabularImportValidationResult<SimpleItem>.Invalid(
                        new TabularRowError
                        {
                            RowNumber = row.RowNumber,
                            Column = "qty",
                            Code = "item:invalid_qty",
                            Message = "Quantity must be a non-negative integer.",
                            RawValue = qtyRaw,
                        }
                    )
                );
            }

            return ValueTask.FromResult(
                TabularImportValidationResult<SimpleItem>.Valid(new SimpleItem(code, qty), code)
            );
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<SimpleItem>> rows,
            CancellationToken cancellationToken
        )
        {
            var map = rows.ToDictionary(
                static r => r.MatchKey,
                static _ => TabularRowOutcome.New,
                StringComparer.Ordinal
            );
            return ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(map);
        }

        public ValueTask CommitChunkAsync(TabularImportChunk<SimpleItem> chunk, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
