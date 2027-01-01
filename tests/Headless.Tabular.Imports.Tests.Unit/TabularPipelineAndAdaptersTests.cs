// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Blobs;
using Headless.Context;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Tabular;
using Headless.Tabular.Storage;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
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

        preview.Errors[0].RowNumber.Should().Be(3);
        preview.Errors[0].Column.Should().Be("qty");
        preview.Errors[0].Code.Should().Be("item:invalid_qty");
        preview.Errors[0].RawValue.Should().Be("not-a-number");

        preview.Errors[1].RowNumber.Should().Be(4);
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
    public async Task should_reject_undefined_quote_mode_at_stage_time()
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

        await using var invalidStream = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,5\n"));
        var actInvalid = () =>
            pipeline
                .StageAsync(
                    new TabularImportStageRequest
                    {
                        ImportType = "items",
                        Format = TabularFormat.Csv,
                        FileName = "invalid.csv",
                        Content = invalidStream,
                        QuoteMode = (TabularQuoteMode)99,
                    },
                    AbortToken
                )
                .AsTask();
        await actInvalid.Should().ThrowAsync<ArgumentException>();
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
        (
            await job.ExecuteAsync(
                new JobContext<TabularImportConfirmArgs>(
                    new JobContext { FunctionName = "tabular.import-confirm" },
                    new TabularImportConfirmArgs(staged.TenantId, staged.ImportId)
                ),
                AbortToken
            )
        ).ThrowIfFailed();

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

    [Fact]
    public void should_reject_sweep_interval_and_preview_ttl_above_upper_bounds()
    {
        var maxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        var validBoundary = new ServiceCollection();
        validBoundary.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o =>
            {
                o.SweepInterval = maxTimerInterval;
                o.MaxPreviewTtl = TimeSpan.FromDays(3650);
                o.DefaultPreviewTtl = TimeSpan.FromDays(3650);
            });
        });
        using (var sp = validBoundary.BuildServiceProvider())
        {
            var options = sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
            options.SweepInterval.Should().Be(maxTimerInterval);
            options.MaxPreviewTtl.Should().Be(TimeSpan.FromDays(3650));
        }

        var sweepTooLong = new ServiceCollection();
        sweepTooLong.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.SweepInterval = TimeSpan.FromMilliseconds(uint.MaxValue));
        });
        using (var sp = sweepTooLong.BuildServiceProvider())
        {
            var act = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        var maxPreviewTooLong = new ServiceCollection();
        maxPreviewTooLong.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.MaxPreviewTtl = TimeSpan.FromDays(3651));
        });
        using (var sp = maxPreviewTooLong.BuildServiceProvider())
        {
            var act = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }

        var defaultPreviewTooLong = new ServiceCollection();
        defaultPreviewTooLong.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o =>
            {
                o.DefaultPreviewTtl = TimeSpan.FromDays(3651);
                o.MaxPreviewTtl = TimeSpan.FromDays(3651);
            });
        });
        using (var sp = defaultPreviewTooLong.BuildServiceProvider())
        {
            var act = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }
    }

    [Fact]
    public async Task should_switch_current_tenant_when_sweeping_expired_staged_blobs()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var innerBlobs = new InMemoryTestBlobStorage();
        var deletesByPath = new Dictionary<string, string?>(StringComparer.Ordinal);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IBlobStorage>(sp => new TenantRecordingBlobStorage(
            innerBlobs,
            sp.GetRequiredService<ICurrentTenant>(),
            deletesByPath
        ));
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.DefaultPreviewTtl = TimeSpan.FromHours(1);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();

        TabularImportRun runA;
        using (currentTenant.Change("tenant-a"))
        {
            await using var msA = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
            runA = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "a.csv",
                    Content = msA,
                },
                AbortToken
            );
        }

        TabularImportRun runB;
        using (currentTenant.Change("tenant-b"))
        {
            await using var msB = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nB-1,2\n"));
            runB = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "b.csv",
                    Content = msB,
                },
                AbortToken
            );
        }

        clock.Advance(TimeSpan.FromHours(2));

        using (currentTenant.Change("ambient-tenant"))
        {
            var result = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
            result.ExpiredRuns.Should().Be(2);
            result.DeletedBlobs.Should().Be(2);
            result.FailedBlobDeletes.Should().Be(0);
            currentTenant.Id.Should().Be("ambient-tenant");
        }

        deletesByPath.Should().ContainKey(runA.StagedBlob.Path).WhoseValue.Should().Be("tenant-a");
        deletesByPath.Should().ContainKey(runB.StagedBlob.Path).WhoseValue.Should().Be("tenant-b");
    }

    [Theory]
    [InlineData("")]
    [InlineData("||")]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\"")]
    public async Task should_reject_invalid_csv_delimiter_before_uploading_in_stage(string delimiter)
    {
        var uploaded = false;
        var blobs = Substitute.For<IBlobStorage>();
        blobs
            .UploadAsync(
                Arg.Any<BlobLocation>(),
                Arg.Any<Stream>(),
                Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                uploaded = true;
                return ValueTask.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
        var act = () =>
            pipeline
                .StageAsync(
                    new TabularImportStageRequest
                    {
                        ImportType = "items",
                        Format = TabularFormat.Csv,
                        FileName = "bad-delim.csv",
                        Delimiter = delimiter,
                        Content = ms,
                    },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        uploaded.Should().BeFalse();
    }

    [Fact]
    public async Task should_store_only_sha256_in_staged_blob_metadata()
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

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportId = "batch-عربي",
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "items.csv",
                OwnerId = "مستخدم-1",
                Content = ms,
            },
            AbortToken
        );

        var info = await blobs.GetBlobInfoAsync(staged.StagedBlob, AbortToken);
        info.Should().NotBeNull();
        info!.Metadata.Should().NotBeNull();
        info.Metadata!.Keys.Should().Equal("sha256");
        info.Metadata["sha256"].Should().Be(staged.ContentSha256);
    }

    [Fact]
    public async Task should_leave_run_previewed_when_confirm_mode_is_invalid_or_dispatcher_service_is_missing()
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
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,5\n"));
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
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var actInvalidMode = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = (TabularConfirmMode)99,
                    },
                    AbortToken
                )
                .AsTask();
        await actInvalidMode.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Previewed);

        var actMissingJob = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Job,
                    },
                    AbortToken
                )
                .AsTask();
        await actMissingJob.Should().ThrowAsync<InvalidOperationException>();
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Previewed);

        var actMissingOutbox = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Outbox,
                    },
                    AbortToken
                )
                .AsTask();
        await actMissingOutbox.Should().ThrowAsync<InvalidOperationException>();
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Previewed);
    }

    [Fact]
    public async Task should_enqueue_the_confirm_job_without_the_application_wide_maximum_lateness()
    {
        // given a host that bounds the lateness of every job
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
            jobs.ConfigureDefaults(static defaults => defaults.WithMaxLateness(TimeSpan.FromMinutes(5)));
        });
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.UseJobsConfirm();
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var store = sp.GetRequiredService<IJobPersistenceProvider>();

        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-1,10\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "jobs.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // when
        var confirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        var control = await sp.GetRequiredService<IJobScheduler>()
            .EnqueueAsync(new TabularImportConfirmArgs(staged.TenantId, staged.ImportId), AbortToken);

        // then the confirm job opts out, while an ordinary enqueue of the same job takes the default
        (await store.GetTimeJobByIdAsync(control, AbortToken))!
            .MaxLatenessTicks.Should()
            .Be(TimeSpan.FromMinutes(5).Ticks);
        (await store.GetTimeJobByIdAsync(confirm.JobId!.Value, AbortToken))!.MaxLatenessTicks.Should().BeNull();
    }

    [Fact]
    public async Task should_redispatch_job_and_outbox_confirm_after_transient_dispatch_failure()
    {
        var blobs = new InMemoryTestBlobStorage();
        var expectedJobId = Guid.NewGuid();
        var jobKeys = new List<string?>();
        var jobAttempts = 0;
        var scheduler = Substitute.For<IJobScheduler>();
        scheduler
            .EnqueueAsync(Arg.Any<TabularImportConfirmArgs>(), Arg.Any<JobOptions?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                jobKeys.Add(callInfo.ArgAt<JobOptions?>(1)?.IdempotencyKey);
                if (Interlocked.Increment(ref jobAttempts) == 1)
                {
                    return Task.FromException<Guid>(new IOException("Transient job store failure."));
                }

                return Task.FromResult(expectedJobId);
            });

        var messageIds = new List<string?>();
        var queueAttempts = 0;
        var queue = Substitute.For<ICommittedQueue>();
        queue
            .EnqueueAsync(
                TabularImportTopics.Confirm,
                Arg.Any<TabularImportConfirmArgs>(),
                Arg.Any<QueueOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(callInfo =>
            {
                var options = callInfo.ArgAt<QueueOptions?>(2);
                messageIds.Add(options?.MessageId);
                if (Interlocked.Increment(ref queueAttempts) == 1)
                {
                    return Task.FromException<PublishReceipt>(new IOException("Transient queue failure."));
                }

                return Task.FromResult(new PublishReceipt(options!.MessageId!, StorageId: null));
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(scheduler);
        services.AddSingleton(queue);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        // Job mode: first dispatch throws, second ConfirmAsync re-dispatches with the same IdempotencyKey.
        await using var msJob = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-1,1\n"));
        var jobRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "job.csv",
                Content = msJob,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(jobRun.ImportId, cancellationToken: AbortToken);

        var actFirstJob = () =>
            pipeline
                .ConfirmAsync(
                    jobRun.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = jobRun.ContentSha256,
                        Mode = TabularConfirmMode.Job,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirstJob.Should().ThrowAsync<IOException>();

        var retryJob = await pipeline.ConfirmAsync(
            jobRun.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = jobRun.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        retryJob.NewlyConfirmed.Should().BeFalse();
        retryJob.JobId.Should().Be(expectedJobId);
        retryJob.Run.Status.Should().Be(TabularImportStatus.Confirming);
        jobKeys.Should().HaveCount(2);
        jobKeys[0].Should().NotBeNullOrEmpty().And.Be(jobKeys[1]);

        // Outbox mode: first dispatch throws, second ConfirmAsync re-dispatches with the same MessageId.
        await using var msOutbox = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nO-1,2\n"));
        var outboxRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "outbox.csv",
                Content = msOutbox,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(outboxRun.ImportId, cancellationToken: AbortToken);

        var actFirstOutbox = () =>
            pipeline
                .ConfirmAsync(
                    outboxRun.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = outboxRun.ContentSha256,
                        Mode = TabularConfirmMode.Outbox,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirstOutbox.Should().ThrowAsync<IOException>();

        var retryOutbox = await pipeline.ConfirmAsync(
            outboxRun.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = outboxRun.ContentSha256,
                Mode = TabularConfirmMode.Outbox,
            },
            AbortToken
        );
        retryOutbox.NewlyConfirmed.Should().BeFalse();
        retryOutbox.MessageId.Should().Be(messageIds[0]);
        retryOutbox.Run.Status.Should().Be(TabularImportStatus.Confirming);
        messageIds.Should().HaveCount(2);
        messageIds[0].Should().NotBeNullOrEmpty().And.Be(messageIds[1]);
    }

    [Fact]
    public async Task should_resume_inline_confirm_or_return_idempotently_when_lease_is_held()
    {
        var blobs = new InMemoryTestBlobStorage();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var hostIdentity = new MutableHostIdentityAccessor("host-a");
        var gate = new InlineConfirmGate();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IHostIdentityAccessor>(hostIdentity);
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(gate);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.ConfirmLeaseDuration = TimeSpan.FromMinutes(2);
            });
            tabular.AddImportHandler<GatedItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        // 1. A repeated inline confirm on a run whose first inline execution failed continues and completes it.
        await using var msRetry = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nR-1,5\n"));
        var retryRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "retry.csv",
                Content = msRetry,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(retryRun.ImportId, cancellationToken: AbortToken);

        gate.ThrowOnce = true;
        var actFirstFail = () =>
            pipeline
                .ConfirmAsync(
                    retryRun.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = retryRun.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirstFail.Should().ThrowAsync<InvalidOperationException>();

        clock.Advance(TimeSpan.FromMinutes(5));
        var resumed = await pipeline.ConfirmAsync(
            retryRun.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = retryRun.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            AbortToken
        );
        resumed.NewlyConfirmed.Should().BeFalse();
        resumed.Run.Status.Should().Be(TabularImportStatus.Completed);
        resumed.Run.Progress.CommittedNewCount.Should().Be(1);

        // 2. While another execution holds the lease, a repeated inline confirm returns without throwing.
        await using var msHeld = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nH-1,5\n"));
        var heldRun = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "held.csv",
                Content = msHeld,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(heldRun.ImportId, cancellationToken: AbortToken);

        gate.PauseOnCommit = true;
        var firstTask = pipeline
            .ConfirmAsync(
                heldRun.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = heldRun.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            )
            .AsTask();

        await gate.Entered.Task.WaitAsync(AbortToken);

        hostIdentity.HostName = "host-b";
        var secondResult = await pipeline.ConfirmAsync(
            heldRun.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = heldRun.ContentSha256,
                Mode = TabularConfirmMode.Inline,
            },
            AbortToken
        );
        secondResult.NewlyConfirmed.Should().BeFalse();
        secondResult.Run.Status.Should().Be(TabularImportStatus.Confirming);

        gate.Release.TrySetResult();
        var firstResult = await firstTask;
        firstResult.NewlyConfirmed.Should().BeTrue();
        firstResult.Run.Status.Should().Be(TabularImportStatus.Completed);
    }

    [Fact]
    public async Task should_release_lease_and_keep_run_confirming_when_handler_is_missing_on_executing_host()
    {
        var blobs = new InMemoryTestBlobStorage();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var scheduler = Substitute.For<IJobScheduler>();
        scheduler
            .EnqueueAsync(Arg.Any<TabularImportConfirmArgs>(), Arg.Any<JobOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Guid.NewGuid()));

        var servicesA = new ServiceCollection();
        servicesA.AddLogging();
        servicesA.AddSingleton<TimeProvider>(clock);
        servicesA.AddSingleton<IHostIdentityAccessor>(new MutableHostIdentityAccessor("host-a"));
        servicesA.AddSingleton<IBlobStorage>(blobs);
        servicesA.AddSingleton(scheduler);
        servicesA.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.ConfirmLeaseDuration = TimeSpan.FromMinutes(5);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var spA = servicesA.BuildServiceProvider();
        var sharedStore = spA.GetRequiredService<ITabularImportStore>();

        // Host B shares the ledger and blob storage but does not register the "items" handler.
        var servicesB = new ServiceCollection();
        servicesB.AddLogging();
        servicesB.AddSingleton<TimeProvider>(clock);
        servicesB.AddSingleton<IHostIdentityAccessor>(new MutableHostIdentityAccessor("host-b"));
        servicesB.AddSingleton<IBlobStorage>(blobs);
        servicesB.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.ConfirmLeaseDuration = TimeSpan.FromMinutes(5);
            });
        });
        servicesB.AddSingleton(sharedStore);

        await using var spB = servicesB.BuildServiceProvider();

        var pipelineA = spA.GetRequiredService<ITabularImportPipeline>();
        var pipelineB = spB.GetRequiredService<ITabularImportPipeline>();
        var inspector = spA.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nX-1,3\n"));
        var staged = await pipelineA.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "items.csv",
                Content = ms,
            },
            AbortToken
        );
        await pipelineA.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        await pipelineA.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );

        var actHostB = () => pipelineB.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask();
        await actHostB.Should().ThrowAsync<InvalidOperationException>();

        // The run must stay Confirming (not Failed) and its lease must be released so Host A can execute at once.
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Confirming);

        var completed = await pipelineA.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_bound_and_make_unique_confirm_lease_holder_per_execution()
    {
        var blobs = new InMemoryTestBlobStorage();
        var longHostName = new string('h', 250);

        var innerServices = new ServiceCollection();
        innerServices.AddHeadlessTabularImports(t => t.UseInMemory());
        await using var innerSp = innerServices.BuildServiceProvider();
        var capturingStore = new HolderCapturingTabularImportStore(innerSp.GetRequiredService<ITabularImportStore>());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostIdentityAccessor>(new MutableHostIdentityAccessor(longHostName));
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });
        services.AddSingleton<ITabularImportStore>(capturingStore);

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        for (var i = 0; i < 2; i++)
        {
            await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,1\n"));
            var staged = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = $"long-{i}.csv",
                    Content = ms,
                },
                AbortToken
            );
            await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
            await pipeline.ConfirmAsync(
                staged.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = staged.ContentSha256,
                    Mode = TabularConfirmMode.Inline,
                },
                AbortToken
            );
        }

        capturingStore.Holders.Should().HaveCount(2);
        capturingStore.Holders[0].Should().NotBe(capturingStore.Holders[1]);
        capturingStore.Holders.Should().OnlyContain(static h => h.Length <= FencingFieldLimits.HolderMaxLength);
    }

    [Fact]
    public async Task should_not_delete_staged_blob_before_complete_confirm_succeeds()
    {
        var blobs = new InMemoryTestBlobStorage();

        var innerServices = new ServiceCollection();
        innerServices.AddHeadlessTabularImports(t => t.UseInMemory());
        await using var innerSp = innerServices.BuildServiceProvider();
        var interceptingStore = new HolderCapturingTabularImportStore(innerSp.GetRequiredService<ITabularImportStore>())
        {
            FailCompleteOnce = true,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.DeleteStagedBlobOnComplete = true;
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });
        services.AddSingleton<ITabularImportStore>(interceptingStore);

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "complete-fail.csv",
                Content = ms,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var actFirst = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirst.Should().ThrowAsync<IOException>();

        // CompleteConfirmAsync failed, so the staged blob must still exist and a retry must complete cleanly.
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();

        var retried = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        retried.Status.Should().Be(TabularImportStatus.Completed);
        retried.BlobDeleted.Should().BeTrue();
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_the_store_error_until_the_failed_run_is_recorded()
    {
        var blobs = new InMemoryTestBlobStorage();

        var innerServices = new ServiceCollection();
        innerServices.AddHeadlessTabularImports(t => t.UseInMemory());
        await using var innerSp = innerServices.BuildServiceProvider();
        var interceptingStore = new HolderCapturingTabularImportStore(innerSp.GetRequiredService<ITabularImportStore>())
        {
            FailRecordingFailureOnce = true,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });
        services.AddSingleton<ITabularImportStore>(interceptingStore);

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "fail-unrecorded.csv",
                Content = ms,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);
        await blobs.DeleteAsync(staged.StagedBlob, AbortToken);

        // The missing file settles the run as Failed, but the store refuses to record that the first time.
        var actFirst = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirst.Should().ThrowAsync<IOException>();
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Confirming);

        // The lease is free again, so a retry runs at once, records the failure, and reports it by its code.
        var actRetry = () => pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask();
        var recordedFailure = await actRetry.Should().ThrowAsync<TabularException>();
        recordedFailure.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportBlobMissing);
        var recorded = await inspector.GetAsync(staged.ImportId, AbortToken);
        recorded!.Status.Should().Be(TabularImportStatus.Failed);
        recorded.FailureCode.Should().Be(TabularImportsErrors.Codes.TabularImportBlobMissing);
    }

    [Fact]
    public async Task should_confirm_with_job_and_outbox_for_max_length_ids_and_out_of_range_preview_ttl()
    {
        var maxTenantId = new string('t', TabularImportFieldLimits.TenantIdMaxLength);
        var maxImportId = new string('i', TabularImportFieldLimits.ImportIdMaxLength);

        // 1. Job mode with 128-char tenant & import IDs and MaxPreviewTtl > 30 days.
        var jobBlobs = new InMemoryTestBlobStorage();
        var jobServices = new ServiceCollection();
        jobServices.AddLogging();
        jobServices.AddSingleton<IBlobStorage>(jobBlobs);
        jobServices.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
        });
        jobServices.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.UseJobsConfirm();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.MaxPreviewTtl = TimeSpan.FromDays(60);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using (var sp = jobServices.BuildServiceProvider())
        {
            var currentTenant = sp.GetRequiredService<ICurrentTenant>();
            var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

            using (currentTenant.Change(maxTenantId))
            {
                await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-1,1\n"));
                var staged = await pipeline.StageAsync(
                    new TabularImportStageRequest
                    {
                        ImportId = maxImportId,
                        ImportType = "items",
                        Format = TabularFormat.Csv,
                        FileName = "max-job.csv",
                        Content = ms,
                    },
                    AbortToken
                );
                await pipeline.PreviewAsync(maxImportId, cancellationToken: AbortToken);

                var confirm = await pipeline.ConfirmAsync(
                    maxImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Job,
                    },
                    AbortToken
                );

                confirm.NewlyConfirmed.Should().BeTrue();
                confirm.JobId.Should().NotBeNull();
            }
        }

        // 2. Job mode with MaxPreviewTtl < 1 second (clamped up to 1 second).
        var shortTtlClock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var shortTtlServices = new ServiceCollection();
        shortTtlServices.AddLogging();
        shortTtlServices.AddSingleton<TimeProvider>(shortTtlClock);
        shortTtlServices.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        shortTtlServices.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
        });
        shortTtlServices.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.UseJobsConfirm();
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.DefaultPreviewTtl = TimeSpan.FromMilliseconds(500);
                o.MaxPreviewTtl = TimeSpan.FromMilliseconds(500);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using (var sp = shortTtlServices.BuildServiceProvider())
        {
            var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
            await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-2,1\n"));
            var staged = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "short-ttl.csv",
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
            confirm.JobId.Should().NotBeNull();
        }

        // 3. Outbox mode with 128-char tenant & import IDs produces an 80-character MessageId.
        var outboxBlobs = new InMemoryTestBlobStorage();
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddLogging();
                services.AddSingleton<IBlobStorage>(outboxBlobs);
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

        var outboxTenant = harness.GetRequiredService<ICurrentTenant>();
        var outboxPipeline = harness.GetRequiredService<ITabularImportPipeline>();

        using (outboxTenant.Change(maxTenantId))
        {
            await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nO-1,1\n"));
            var staged = await outboxPipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportId = maxImportId,
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "max-outbox.csv",
                    Content = ms,
                },
                AbortToken
            );
            await outboxPipeline.PreviewAsync(maxImportId, cancellationToken: AbortToken);

            var confirm = await outboxPipeline.ConfirmAsync(
                maxImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = staged.ContentSha256,
                    Mode = TabularConfirmMode.Outbox,
                },
                AbortToken
            );

            confirm.NewlyConfirmed.Should().BeTrue();
            confirm.MessageId.Should().NotBeNull();
            confirm.MessageId!.Should().StartWith("tabular-confirm:").And.HaveLength(80);
        }
    }

    private sealed class TenantRecordingBlobStorage(
        InMemoryTestBlobStorage inner,
        ICurrentTenant currentTenant,
        Dictionary<string, string?> deletesByPath
    ) : IBlobStorage
    {
        public bool RequiresContainerProvisioning => inner.RequiresContainerProvisioning;

        public ValueTask UploadAsync(
            BlobLocation location,
            Stream content,
            string? contentType = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default
        ) => inner.UploadAsync(location, content, contentType, metadata, cancellationToken);

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
            string container,
            IReadOnlyCollection<BlobUploadRequest> blobs,
            CancellationToken cancellationToken = default
        ) => inner.BulkUploadAsync(container, blobs, cancellationToken);

        public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default)
        {
            deletesByPath[location.Path] = currentTenant.Id;
            return inner.DeleteAsync(location, cancellationToken);
        }

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
            string container,
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default
        ) => inner.BulkDeleteAsync(container, paths, cancellationToken);

        public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            inner.DeleteAllAsync(query, cancellationToken);

        public ValueTask<bool> MoveAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => inner.MoveAsync(source, destination, cancellationToken);

        public ValueTask<bool> CopyAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => inner.CopyAsync(source, destination, cancellationToken);

        public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(location, cancellationToken);

        public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => inner.OpenReadStreamAsync(location, cancellationToken);

        public ValueTask<BlobInfo?> GetBlobInfoAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => inner.GetBlobInfoAsync(location, cancellationToken);

        public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            inner.ListAsync(query, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class HolderCapturingTabularImportStore(ITabularImportStore inner) : ITabularImportStore
    {
        public List<string> Holders { get; } = [];
        public bool FailCompleteOnce { get; set; }
        public bool FailRecordingFailureOnce { get; set; }

        public void ValidateEnlistment(Headless.UnitOfWork.IUnitOfWork unitOfWork) =>
            inner.ValidateEnlistment(unitOfWork);

        public ValueTask<TabularImportRun> InsertStagedAsync(
            TabularImportStageInsert insert,
            CancellationToken cancellationToken = default
        ) => inner.InsertStagedAsync(insert, cancellationToken);

        public ValueTask<bool> DeleteStagedRunAsync(
            TabularImportRunKey key,
            BlobLocation expectedBlob,
            CancellationToken cancellationToken = default
        ) => inner.DeleteStagedRunAsync(key, expectedBlob, cancellationToken);

        public ValueTask<TabularImportStoredRun?> GetWithOptionsAsync(
            TabularImportRunKey key,
            CancellationToken cancellationToken = default
        ) => inner.GetWithOptionsAsync(key, cancellationToken);

        public ValueTask<TabularImportRun?> GetAsync(
            TabularImportRunKey key,
            CancellationToken cancellationToken = default
        ) => inner.GetAsync(key, cancellationToken);

        public ValueTask<TabularImportPage> ListAsync(
            string tenantId,
            TabularImportQuery query,
            CancellationToken cancellationToken = default
        ) => inner.ListAsync(tenantId, query, cancellationToken);

        public ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
            TabularImportRunKey key,
            TabularImportRowResultQuery query,
            CancellationToken cancellationToken = default
        ) => inner.ListRowResultsAsync(key, query, cancellationToken);

        public ValueTask<TabularImportStatusCounts> GetCountsAsync(
            string tenantId,
            string? importType,
            CancellationToken cancellationToken = default
        ) => inner.GetCountsAsync(tenantId, importType, cancellationToken);

        public ValueTask<TabularImportRun> RecordPreviewAsync(
            TabularImportRunKey key,
            TabularImportPreviewUpdate update,
            CancellationToken cancellationToken = default
        ) => inner.RecordPreviewAsync(key, update, cancellationToken);

        public ValueTask<TabularConfirmTransitionResult> TryBeginConfirmAsync(
            Headless.UnitOfWork.IUnitOfWork? unitOfWork,
            TabularImportRunKey key,
            string expectedContentSha256,
            TabularConfirmMode mode,
            bool allowInvalidRows,
            string? confirmedBy = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default
        ) =>
            inner.TryBeginConfirmAsync(
                unitOfWork,
                key,
                expectedContentSha256,
                mode,
                allowInvalidRows,
                confirmedBy,
                metadata,
                cancellationToken
            );

        public ValueTask<TabularConfirmLeaseAcquisition> AcquireConfirmLeaseAsync(
            TabularImportRunKey key,
            string holder,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default
        )
        {
            Holders.Add(holder);
            return inner.AcquireConfirmLeaseAsync(key, holder, leaseDuration, cancellationToken);
        }

        public ValueTask ReleaseConfirmLeaseAsync(
            TabularImportRunKey key,
            long leaseGeneration,
            CancellationToken cancellationToken = default
        ) => inner.ReleaseConfirmLeaseAsync(key, leaseGeneration, cancellationToken);

        public ValueTask RecordChunkCheckpointAsync(
            Headless.UnitOfWork.IUnitOfWork? unitOfWork,
            TabularImportCheckpoint checkpoint,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default
        ) => inner.RecordChunkCheckpointAsync(unitOfWork, checkpoint, leaseDuration, cancellationToken);

        public ValueTask<TabularImportRun> CompleteConfirmAsync(
            TabularImportRunKey key,
            long leaseGeneration,
            Func<Headless.UnitOfWork.IUnitOfWork, TabularImportRun, CancellationToken, ValueTask>? onCompleting = null,
            CancellationToken cancellationToken = default
        )
        {
            if (FailCompleteOnce)
            {
                FailCompleteOnce = false;
                return ValueTask.FromException<TabularImportRun>(new IOException("Simulated complete failure."));
            }

            return inner.CompleteConfirmAsync(key, leaseGeneration, onCompleting, cancellationToken);
        }

        public ValueTask<TabularImportRun> FailConfirmAsync(
            TabularImportRunKey key,
            long leaseGeneration,
            string failureCode,
            string failureMessage,
            CancellationToken cancellationToken = default
        )
        {
            if (FailRecordingFailureOnce)
            {
                FailRecordingFailureOnce = false;
                return ValueTask.FromException<TabularImportRun>(new IOException("Simulated record failure."));
            }

            return inner.FailConfirmAsync(key, leaseGeneration, failureCode, failureMessage, cancellationToken);
        }

        public ValueTask<bool> CancelAsync(TabularImportRunKey key, CancellationToken cancellationToken = default) =>
            inner.CancelAsync(key, cancellationToken);

        public ValueTask<TabularSweepClaimResult> ClaimExpiredForSweepAsync(
            int batchSize,
            bool includeCompleted,
            TimeSpan? stalledConfirmTimeout = null,
            CancellationToken cancellationToken = default
        ) => inner.ClaimExpiredForSweepAsync(batchSize, includeCompleted, stalledConfirmTimeout, cancellationToken);

        public ValueTask MarkBlobDeletedAsync(TabularImportRunKey key, CancellationToken cancellationToken = default) =>
            inner.MarkBlobDeletedAsync(key, cancellationToken);

        public ValueTask MarkBlobsDeletedAsync(
            IReadOnlyCollection<TabularImportRunKey> keys,
            CancellationToken cancellationToken = default
        ) => inner.MarkBlobsDeletedAsync(keys, cancellationToken);

        public ValueTask RecordBlobDeleteFailuresAsync(
            IReadOnlyCollection<TabularImportRunKey> keys,
            CancellationToken cancellationToken = default
        ) => inner.RecordBlobDeleteFailuresAsync(keys, cancellationToken);

        public ValueTask<IReadOnlyList<TabularRetentionCandidate>> FindRetentionCandidatesAsync(
            TimeSpan retentionWindow,
            TabularRetentionCursor? afterCursor,
            int batchSize,
            CancellationToken cancellationToken = default
        ) => inner.FindRetentionCandidatesAsync(retentionWindow, afterCursor, batchSize, cancellationToken);

        public ValueTask<TabularRetentionDeleteResult> DeletePurgeableRunsAsync(
            IReadOnlyCollection<TabularImportRunKey> keys,
            TimeSpan retentionWindow,
            CancellationToken cancellationToken = default
        ) => inner.DeletePurgeableRunsAsync(keys, retentionWindow, cancellationToken);
    }

    [Fact]
    public async Task should_clear_ambient_tenant_when_confirm_job_or_consumer_executes_host_scoped_import()
    {
        var blobs = new InMemoryTestBlobStorage();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(Substitute.For<IJobScheduler>());
        services.AddSingleton(Substitute.For<ICommittedQueue>());
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();
        var currentTenant = sp.GetRequiredService<ICurrentTenant>();

        // Stage two host-scoped imports (TenantId == "").
        TabularImportRun jobStaged;
        TabularImportRun outboxStaged;
        using (currentTenant.Change(null))
        {
            await using var ms1 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nHOST-J,1\n"));
            jobStaged = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "host-job.csv",
                    Content = ms1,
                },
                AbortToken
            );
            await pipeline.PreviewAsync(jobStaged.ImportId, cancellationToken: AbortToken);
            await pipeline.ConfirmAsync(
                jobStaged.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = jobStaged.ContentSha256,
                    Mode = TabularConfirmMode.Job,
                },
                AbortToken
            );

            await using var ms2 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nHOST-O,2\n"));
            outboxStaged = await pipeline.StageAsync(
                new TabularImportStageRequest
                {
                    ImportType = "items",
                    Format = TabularFormat.Csv,
                    FileName = "host-outbox.csv",
                    Content = ms2,
                },
                AbortToken
            );
            await pipeline.PreviewAsync(outboxStaged.ImportId, cancellationToken: AbortToken);
            await pipeline.ConfirmAsync(
                outboxStaged.ImportId,
                new TabularImportConfirmRequest
                {
                    ExpectedContentSha256 = outboxStaged.ContentSha256,
                    Mode = TabularConfirmMode.Outbox,
                },
                AbortToken
            );
        }

        // Execute both adapters while an ambient tenant is active on the worker scope.
        using (currentTenant.Change("ambient-tenant"))
        {
            var job = ActivatorUtilities.CreateInstance<TabularImportConfirmJob>(sp);
            (
                await job.ExecuteAsync(
                    new JobContext<TabularImportConfirmArgs>(
                        new JobContext { FunctionName = "tabular.import-confirm" },
                        new TabularImportConfirmArgs(string.Empty, jobStaged.ImportId)
                    ),
                    AbortToken
                )
            ).ThrowIfFailed();
            currentTenant.Id.Should().Be("ambient-tenant");

            var consumer = ActivatorUtilities.CreateInstance<TabularImportConfirmConsumer>(sp);
            (
                await consumer.ConsumeAsync(
                    new ConsumeContext<TabularImportConfirmArgs>
                    {
                        Message = new TabularImportConfirmArgs(string.Empty, outboxStaged.ImportId),
                        MessageId = "msg-host-outbox",
                        CorrelationId = null,
                        Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
                        Timestamp = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                        MessageName = TabularImportConfirmArgs.QueueName,
                        Lane = MessageLane.Queue,
                    },
                    AbortToken
                )
            ).ThrowIfFailed();
            currentTenant.Id.Should().Be("ambient-tenant");
        }

        using (currentTenant.Change(null))
        {
            (await inspector.GetAsync(jobStaged.ImportId, AbortToken))!
                .Status.Should()
                .Be(TabularImportStatus.Completed);
            (await inspector.GetAsync(outboxStaged.ImportId, AbortToken))!
                .Status.Should()
                .Be(TabularImportStatus.Completed);
        }
    }

    [Fact]
    public async Task should_reject_invalid_file_name_and_culture_in_stage_before_uploading_blob()
    {
        var uploaded = false;
        var blobs = Substitute.For<IBlobStorage>();
        blobs
            .UploadAsync(
                Arg.Any<BlobLocation>(),
                Arg.Any<Stream>(),
                Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                uploaded = true;
                return ValueTask.CompletedTask;
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        async Task assertStageFailsAsync<TException>(TabularImportStageRequest request)
            where TException : Exception
        {
            var act = () => pipeline.StageAsync(request, AbortToken).AsTask();
            await act.Should().ThrowAsync<TException>();
            uploaded.Should().BeFalse();
        }

        await using var ms1 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
        await assertStageFailsAsync<ArgumentOutOfRangeException>(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = new string('a', TabularImportFieldLimits.FileNameMaxLength + 1),
                Content = ms1,
            }
        );

        await using var ms2 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
        await assertStageFailsAsync<ArgumentException>(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "bad\0name.csv",
                Content = ms2,
            }
        );

        await using var ms3 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
        await assertStageFailsAsync<ArgumentException>(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "bad\uD800name.csv",
                Content = ms3,
            }
        );

        await using var ms4 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,1\n"));
        await assertStageFailsAsync<ArgumentNullException>(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "ok.csv",
                Culture = null!,
                Content = ms4,
            }
        );
    }

    private sealed class MutableHostIdentityAccessor(string hostName) : IHostIdentityAccessor
    {
        public string ApplicationName => "tests";

        public string HostName { get; set; } = hostName;
    }

    private sealed class InlineConfirmGate
    {
        public bool ThrowOnce { get; set; }
        public bool PauseOnCommit { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedItemHandler(InlineConfirmGate gate) : ITabularImportHandler<SimpleItem>
    {
        public string ImportType => "items";

        public ValueTask<TabularImportValidationResult<SimpleItem>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var code = row.GetString("code")!;
            var qty = int.Parse(row.GetString("qty")!, NumberStyles.Integer, culture);
            return ValueTask.FromResult(
                TabularImportValidationResult<SimpleItem>.Valid(new SimpleItem(code, qty), code)
            );
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<SimpleItem>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(static r => r.MatchKey, static _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );

        public async ValueTask CommitChunkAsync(
            TabularImportChunk<SimpleItem> chunk,
            CancellationToken cancellationToken
        )
        {
            if (gate.ThrowOnce)
            {
                gate.ThrowOnce = false;
                throw new InvalidOperationException("Simulated inline failure.");
            }

            if (gate.PauseOnCommit)
            {
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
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

    [Theory]
    [InlineData("/")]
    [InlineData("///")]
    [InlineData("/ /")]
    [InlineData("../escape")]
    [InlineData("staged/../escape")]
    [InlineData("staged\0bad")]
    [InlineData("staged\nbad")]
    [InlineData("\\abs")]
    public void should_reject_slash_only_and_invalid_staging_prefix_in_options(string prefix)
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.StagingPrefix = prefix);
        });

        using var sp = services.BuildServiceProvider();
        var act = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_stage_safely_when_staging_prefix_is_empty_or_unvalidated_slashes()
    {
        var blobs = new InMemoryTestBlobStorage();
        var optionsMonitor = Substitute.For<IOptionsMonitor<TabularImportsOptions>>();
        optionsMonitor.CurrentValue.Returns(new TabularImportsOptions { StagingPrefix = "/", SweepInterval = null });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });
        services.AddSingleton(optionsMonitor);

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nS-1,5\n"));
        var staged = await pipeline.StageAsync(_CreateStageRequest(ms), AbortToken);

        staged.StagedBlob.Path.Should().NotStartWith("/");
        (await blobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_release_confirm_lease_and_log_missing_handler_without_chunk_failure_when_handler_is_absent()
    {
        var blobs = new InMemoryTestBlobStorage();
        var loggedEventIds = new List<int>();
        var captureLogger = new RecordingLogger<Headless.Tabular.Pipeline.TabularImportPipeline>(loggedEventIds);

        await using var first = _CreateHost(blobs, withHandler: true);
        var sharedStore = first.GetRequiredService<ITabularImportStore>();

        var secondServices = new ServiceCollection();
        secondServices.AddLogging();
        secondServices.AddSingleton<IBlobStorage>(blobs);
        secondServices.AddSingleton<ILogger<Headless.Tabular.Pipeline.TabularImportPipeline>>(captureLogger);
        secondServices.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
        });
        secondServices.AddSingleton(sharedStore);
        await using var second = secondServices.BuildServiceProvider();

        var firstPipeline = first.GetRequiredService<ITabularImportPipeline>();
        var secondPipeline = second.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nH-1,3\n"));
        var staged = await firstPipeline.StageAsync(_CreateStageRequest(ms), AbortToken);
        await firstPipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        await sharedStore.TryBeginConfirmAsync(
            unitOfWork: null,
            new TabularImportRunKey(staged.TenantId, staged.ImportId),
            staged.ContentSha256,
            TabularConfirmMode.Job,
            allowInvalidRows: false,
            cancellationToken: AbortToken
        );

        var act = () => secondPipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'items'*");

        // Must NOT log EventId 8101 (ConfirmChunkFailed); must log the dedicated missing-handler event instead.
        loggedEventIds.Should().NotContain(8101);
        loggedEventIds.Should().Contain(8109);

        // Lease was released immediately so Host 1 can execute and complete right away without advancing the clock.
        var completed = await firstPipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_negative_max_errors_in_preview_while_allowing_zero()
    {
        var blobs = new InMemoryTestBlobStorage();
        await using var sp = _CreateHost(blobs, withHandler: true);
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nOK-1,5\nBAD-1,nope\n,3\n"));
        var staged = await pipeline.StageAsync(_CreateStageRequest(ms), AbortToken);

        var actNegative = () =>
            pipeline
                .PreviewAsync(staged.ImportId, new TabularImportPreviewRequest { MaxErrors = -1 }, AbortToken)
                .AsTask();
        await actNegative.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var zeroPreview = await pipeline.PreviewAsync(
            staged.ImportId,
            new TabularImportPreviewRequest { MaxErrors = 0 },
            AbortToken
        );
        zeroPreview.Errors.Should().BeEmpty();
        zeroPreview.ErrorsTruncated.Should().BeTrue();
        zeroPreview.Run.Progress.PreviewErrorCount.Should().Be(2);
    }

    [Fact]
    public void should_validate_stalled_confirm_timeout_option_bounds()
    {
        var valid = new ServiceCollection();
        valid.AddHeadlessTabularImports(t =>
        {
            t.UseInMemory();
            t.ConfigureOptions(o => o.StalledConfirmTimeout = TimeSpan.FromHours(24));
        });
        using (var sp = valid.BuildServiceProvider())
        {
            sp.GetRequiredService<IOptions<TabularImportsOptions>>()
                .Value.StalledConfirmTimeout.Should()
                .Be(TimeSpan.FromHours(24));
        }

        foreach (var bad in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromDays(3651) })
        {
            var invalid = new ServiceCollection();
            invalid.AddHeadlessTabularImports(t =>
            {
                t.UseInMemory();
                t.ConfigureOptions(o => o.StalledConfirmTimeout = bad);
            });
            using var sp = invalid.BuildServiceProvider();
            var act = () => sp.GetRequiredService<IOptions<TabularImportsOptions>>().Value;
            act.Should().Throw<OptionsValidationException>();
        }
    }

    [Fact]
    public async Task should_reject_zero_row_file_with_missing_headers_in_preview_and_fail_confirm_when_headers_invalid()
    {
        var blobs = new InMemoryTestBlobStorage();
        var headerState = new HeaderValidatingState();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(headerState);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<HeaderValidatingHandler, SimpleItem>("strict-headers");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        // 0-row file with wrong headers must be rejected during PreviewAsync and remain Staged.
        await using var badHeaderStream = new MemoryStream(Encoding.UTF8.GetBytes("wrong_col\n"));
        var stagedBad = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "strict-headers",
                Format = TabularFormat.Csv,
                FileName = "bad-headers.csv",
                Content = badHeaderStream,
            },
            AbortToken
        );

        var actPreviewBad = () => pipeline.PreviewAsync(stagedBad.ImportId, cancellationToken: AbortToken).AsTask();
        var badEx = await actPreviewBad.Should().ThrowAsync<TabularException>();
        badEx.Which.Code.Should().Be(TabularImportsErrors.Codes.TabularImportInvalidHeaders);
        headerState.SeenHeaders.Should().ContainSingle().Which.Should().Equal("wrong_col");
        (await inspector.GetAsync(stagedBad.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Staged);

        // 0-row file with required headers passes preview cleanly with TotalRows = 0.
        await using var okHeaderStream = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\n"));
        var stagedOk = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "strict-headers",
                Format = TabularFormat.Csv,
                FileName = "empty-valid.csv",
                Content = okHeaderStream,
            },
            AbortToken
        );

        var previewOk = await pipeline.PreviewAsync(stagedOk.ImportId, cancellationToken: AbortToken);
        previewOk.Run.Status.Should().Be(TabularImportStatus.Previewed);
        previewOk.Run.Progress.TotalRows.Should().Be(0);

        // If header requirements tighten before confirm, ExecuteConfirmAsync settles the run as Failed and calls OnFailedAsync.
        headerState.RequireExtraColumn = "department";
        var actConfirm = () =>
            pipeline
                .ConfirmAsync(
                    stagedOk.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = stagedOk.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();
        var confirmEx = await actConfirm.Should().ThrowAsync<TabularException>();
        confirmEx.Which.Code.Should().Be("import:missing_department");

        var failed = await inspector.GetAsync(stagedOk.ImportId, AbortToken);
        failed!.Status.Should().Be(TabularImportStatus.Failed);
        failed.FailureCode.Should().Be("import:missing_department");
        headerState.FailedRunIds.Should().Equal(stagedOk.ImportId);
    }

    [Fact]
    public async Task should_invoke_execution_hooks_around_confirm_job_with_flowing_asynclocal_and_terminal_callbacks()
    {
        var blobs = new InMemoryTestBlobStorage();
        var hookState = new HookObservationState();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(hookState);
        services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.DisableStartupInitialization();
        });
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.UseJobsConfirm();
            tabular.AddImportHandler<HookAwareImportHandler, SimpleItem>("hooked-items");
            tabular.AddExecutionHook<PrincipalRestoringExecutionHook>();
            tabular.AddExecutionHook<ThrowingCompletionExecutionHook>();
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-1,4\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "hooked-items",
                Format = TabularFormat.Csv,
                FileName = "hooked.csv",
                OwnerId = "uploader-1",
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
                ConfirmedBy = "approver-9",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["actor_role"] = "reviewer" },
            },
            AbortToken
        );
        confirm.NewlyConfirmed.Should().BeTrue();
        confirm.Run.ConfirmedBy.Should().Be("approver-9");
        confirm.Run.Metadata.Should().ContainKey("actor_role").WhoseValue.Should().Be("reviewer");

        // Execute through TabularImportConfirmJob to prove background job execution flows ambient context and hooks.
        var job = ActivatorUtilities.CreateInstance<TabularImportConfirmJob>(sp);
        (
            await job.ExecuteAsync(
                new JobContext<TabularImportConfirmArgs>(
                    new JobContext { FunctionName = "tabular.import-confirm" },
                    new TabularImportConfirmArgs(staged.TenantId, staged.ImportId)
                ),
                AbortToken
            )
        ).ThrowIfFailed();

        var finalRun = await inspector.GetAsync(staged.ImportId, AbortToken);
        finalRun!.Status.Should().Be(TabularImportStatus.Completed);

        // Ambient AsyncLocal flowed into header validation, parse, classify, commit, and both OnCompleted hooks
        // despite async suspension inside OnExecuteConfirmAsync, and disposed after execution.
        HookObservationState.AmbientActor.Value.Should().BeNull();
        hookState
            .ObservedActorsInHandler.Should()
            .Equal(
                "headers:approver-9:reviewer",
                "parse:approver-9:reviewer",
                "classify:approver-9:reviewer",
                "commit:approver-9:reviewer"
            );
        hookState
            .CompletedEvents.Should()
            .Equal(
                $"outer:{staged.ImportId}:Completed:approver-9:reviewer",
                $"handler:{staged.ImportId}:Completed:approver-9:reviewer"
            );
        hookState.FailedEvents.Should().BeEmpty();

        // Now verify coded TabularException triggers OnFailedAsync inside the restored ambient scope.
        hookState.Reset();
        await using var ms2 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-2,5\n"));
        var staged2 = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "hooked-items",
                Format = TabularFormat.Csv,
                FileName = "missing-blob.csv",
                Content = ms2,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged2.ImportId, cancellationToken: AbortToken);
        await pipeline.ConfirmAsync(
            staged2.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged2.ContentSha256,
                Mode = TabularConfirmMode.Job,
                ConfirmedBy = "approver-11",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["actor_role"] = "ops" },
            },
            AbortToken
        );
        await blobs.DeleteAsync(staged2.StagedBlob, AbortToken);

        var actMissing = () => pipeline.ExecuteConfirmAsync(staged2.ImportId, AbortToken).AsTask();
        await actMissing.Should().ThrowAsync<TabularException>();

        HookObservationState.AmbientActor.Value.Should().BeNull();
        hookState.CompletedEvents.Should().BeEmpty();
        hookState
            .FailedEvents.Should()
            .Equal(
                $"outer:{staged2.ImportId}:Failed:{TabularImportsErrors.Codes.TabularImportBlobMissing}:approver-11:ops",
                $"handler:{staged2.ImportId}:Failed:{TabularImportsErrors.Codes.TabularImportBlobMissing}:approver-11:ops"
            );

        // Verify transient non-tabular failure triggers neither OnCompletedAsync nor OnFailedAsync.
        hookState.Reset();
        hookState.ThrowTransientInCommit = true;
        await using var ms3 = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nA-3,5\n"));
        var staged3 = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "hooked-items",
                Format = TabularFormat.Csv,
                FileName = "transient.csv",
                Content = ms3,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged3.ImportId, cancellationToken: AbortToken);
        var actTransient = () =>
            pipeline
                .ConfirmAsync(
                    staged3.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged3.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                        ConfirmedBy = "approver-12",
                    },
                    AbortToken
                )
                .AsTask();
        await actTransient.Should().ThrowAsync<IOException>();
        HookObservationState.AmbientActor.Value.Should().BeNull();
        hookState.CompletedEvents.Should().BeEmpty();
        hookState.FailedEvents.Should().BeEmpty();
    }

    private sealed class HeaderValidatingState
    {
        public List<IReadOnlyList<string>> SeenHeaders { get; } = [];
        public string? RequireExtraColumn { get; set; }
        public List<string> FailedRunIds { get; } = [];
    }

    private sealed class HeaderValidatingHandler(HeaderValidatingState state)
        : ITabularImportHandler<SimpleItem>,
            ITabularImportExecutionHook
    {
        public string ImportType => "strict-headers";

        public ValueTask<Error?> ValidateHeadersAsync(
            IReadOnlyList<string> headers,
            CancellationToken cancellationToken
        )
        {
            state.SeenHeaders.Add([.. headers]);
            if (
                !headers.Contains("code", StringComparer.OrdinalIgnoreCase)
                || !headers.Contains("qty", StringComparer.OrdinalIgnoreCase)
            )
            {
                return ValueTask.FromResult<Error?>(TabularImportsErrors.TabularImportInvalidHeaders());
            }

            if (state.RequireExtraColumn is { } extra && !headers.Contains(extra, StringComparer.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult<Error?>(
                    Error.InvalidRequest("import:missing_department", "Missing required department column.")
                );
            }

            return ValueTask.FromResult<Error?>(null);
        }

        public ValueTask<TabularImportValidationResult<SimpleItem>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult(
                TabularImportValidationResult<SimpleItem>.Valid(
                    new SimpleItem(row.GetString("code")!, int.Parse(row.GetString("qty")!, culture)),
                    row.GetString("code")!
                )
            );

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<SimpleItem>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(static r => r.MatchKey, static _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );

        public ValueTask CommitChunkAsync(TabularImportChunk<SimpleItem> chunk, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask OnFailedAsync(TabularImportRun run, Exception exception, CancellationToken cancellationToken)
        {
            state.FailedRunIds.Add(run.ImportId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HookObservationState
    {
        public static AsyncLocal<string?> AmbientActor { get; } = new();
        public List<string> ObservedActorsInHandler { get; } = [];
        public List<string> CompletedEvents { get; } = [];
        public List<string> FailedEvents { get; } = [];
        public bool ThrowTransientInCommit { get; set; }

        public void Reset()
        {
            ObservedActorsInHandler.Clear();
            CompletedEvents.Clear();
            FailedEvents.Clear();
            ThrowTransientInCommit = false;
        }
    }

    private sealed class PrincipalRestoringExecutionHook(HookObservationState state) : ITabularImportExecutionHook
    {
        public async ValueTask OnExecuteConfirmAsync(
            TabularImportRun run,
            Func<CancellationToken, ValueTask> next,
            CancellationToken cancellationToken
        )
        {
            // Yield asynchronously before setting AsyncLocal to prove ExecutionContext flows down into next().
            await Task.Yield();
            var previous = HookObservationState.AmbientActor.Value;
            var role = run.Metadata?.GetValueOrDefault("actor_role") ?? "none";
            HookObservationState.AmbientActor.Value = $"{run.ConfirmedBy}:{role}";
            try
            {
                await next(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                HookObservationState.AmbientActor.Value = previous;
            }
        }

        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken)
        {
            state.CompletedEvents.Add($"outer:{run.ImportId}:{run.Status}:{HookObservationState.AmbientActor.Value}");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFailedAsync(TabularImportRun run, Exception exception, CancellationToken cancellationToken)
        {
            var code = exception is TabularException tex ? tex.Code : exception.GetType().Name;
            state.FailedEvents.Add(
                $"outer:{run.ImportId}:{run.Status}:{code}:{HookObservationState.AmbientActor.Value}"
            );
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingCompletionExecutionHook : ITabularImportExecutionHook
    {
        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken) =>
            ValueTask.FromException(new InvalidOperationException("Simulated notification failure."));

        public ValueTask OnFailedAsync(
            TabularImportRun run,
            Exception exception,
            CancellationToken cancellationToken
        ) => ValueTask.FromException(new InvalidOperationException("Simulated failure notification error."));
    }

    private sealed class HookAwareImportHandler(HookObservationState state)
        : ITabularImportHandler<SimpleItem>,
            ITabularImportExecutionHook
    {
        public string ImportType => "hooked-items";

        public ValueTask<Error?> ValidateHeadersAsync(
            IReadOnlyList<string> headers,
            CancellationToken cancellationToken
        )
        {
            if (HookObservationState.AmbientActor.Value is { } actor)
            {
                state.ObservedActorsInHandler.Add($"headers:{actor}");
            }

            return ValueTask.FromResult<Error?>(null);
        }

        public ValueTask<TabularImportValidationResult<SimpleItem>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            if (HookObservationState.AmbientActor.Value is { } actor)
            {
                state.ObservedActorsInHandler.Add($"parse:{actor}");
            }

            return ValueTask.FromResult(
                TabularImportValidationResult<SimpleItem>.Valid(
                    new SimpleItem(row.GetString("code")!, int.Parse(row.GetString("qty")!, culture)),
                    row.GetString("code")!
                )
            );
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<SimpleItem>> rows,
            CancellationToken cancellationToken
        )
        {
            if (HookObservationState.AmbientActor.Value is { } actor)
            {
                state.ObservedActorsInHandler.Add($"classify:{actor}");
            }

            return ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(static r => r.MatchKey, static _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );
        }

        public ValueTask CommitChunkAsync(TabularImportChunk<SimpleItem> chunk, CancellationToken cancellationToken)
        {
            if (HookObservationState.AmbientActor.Value is { } actor)
            {
                state.ObservedActorsInHandler.Add($"commit:{actor}");
            }

            if (state.ThrowTransientInCommit)
            {
                return ValueTask.FromException(new IOException("Simulated transient DB failure."));
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken)
        {
            state.CompletedEvents.Add($"handler:{run.ImportId}:{run.Status}:{HookObservationState.AmbientActor.Value}");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFailedAsync(TabularImportRun run, Exception exception, CancellationToken cancellationToken)
        {
            var code = exception is TabularException tex ? tex.Code : exception.GetType().Name;
            state.FailedEvents.Add(
                $"handler:{run.ImportId}:{run.Status}:{code}:{HookObservationState.AmbientActor.Value}"
            );
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task should_enqueue_fresh_confirm_job_when_prior_confirm_job_ended_failed_within_idempotency_ttl()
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
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.MaxPreviewTtl = TimeSpan.FromHours(24);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var jobStore = sp.GetRequiredService<IJobPersistenceProvider>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-RETRY,10\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "retry-job.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var firstConfirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        firstConfirm.NewlyConfirmed.Should().BeTrue();
        var firstJobId = firstConfirm.JobId!.Value;

        // While the first confirm job is still live (Idle), repeating ConfirmAsync deduplicates to the same job ID.
        var dedupConfirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        dedupConfirm.NewlyConfirmed.Should().BeFalse();
        dedupConfirm.JobId.Should().Be(firstJobId);

        // Simulate the first confirm job exhausting retries and ending terminally Failed while run remains Confirming.
        var claimed = await jobStore.AcquireImmediateTimeJobsAsync([firstJobId], AbortToken);
        claimed.Should().ContainSingle();
        var failedState = new JobExecutionState
        {
            FunctionName = "tabular.import-confirm",
            JobId = firstJobId,
            ClaimOwner = claimed[0].Lease.Holder,
            ClaimGeneration = claimed[0].Lease.Generation,
        }
            .SetProperty(x => x.Status, JobStatus.Failed)
            .SetProperty(x => x.ExceptionDetails, "Simulated exhausted retries.");
        (await jobStore.UpdateTimeJobAsync(failedState, AbortToken)).Should().Be(1);
        (await jobStore.GetTimeJobByIdAsync(firstJobId, AbortToken))!.Status.Should().Be(JobStatus.Failed);

        // Calling ConfirmAsync again must enqueue a brand new runnable job instead of returning the dead job ID.
        var resumedConfirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        resumedConfirm.NewlyConfirmed.Should().BeFalse();
        resumedConfirm.JobId.Should().NotBeNull().And.NotBe(firstJobId);
        var secondJobId = resumedConfirm.JobId!.Value;
        (await jobStore.GetTimeJobByIdAsync(secondJobId, AbortToken))!.Status.Should().Be(JobStatus.Idle);

        // Repeating ConfirmAsync while the second job is live deduplicates onto the second job ID.
        var dedupSecond = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        dedupSecond.JobId.Should().Be(secondJobId);

        // Executing the fresh confirm job completes the import cleanly.
        var job = ActivatorUtilities.CreateInstance<TabularImportConfirmJob>(sp);
        (
            await job.ExecuteAsync(
                new JobContext<TabularImportConfirmArgs>(
                    new JobContext { FunctionName = "tabular.import-confirm" },
                    new TabularImportConfirmArgs(staged.TenantId, staged.ImportId)
                ),
                AbortToken
            )
        ).ThrowIfFailed();

        var finalRun = await inspector.GetAsync(staged.ImportId, AbortToken);
        finalRun!.Status.Should().Be(TabularImportStatus.Completed);
        finalRun.Progress.CommittedNewCount.Should().Be(1);
    }

    [Fact]
    public async Task should_insert_ledger_row_before_uploading_blob_so_upload_crash_leaves_no_unowned_orphan_blob()
    {
        var innerBlobs = new InMemoryTestBlobStorage();
        var observedLedgerRowBeforeUpload = false;
        ITabularImportInspector? inspector = null;

        var crashOnUploadBlobs = new InterceptingUploadBlobStorage(
            innerBlobs,
            onBeforeUpload: async (location, ct) =>
            {
                var page = await inspector!.ListAsync(cancellationToken: ct);
                observedLedgerRowBeforeUpload = page.Items.Any(r =>
                    r.StagedBlob.Equals(location) && r.Status == TabularImportStatus.Staged
                );
            },
            failAfterUploadAccepted: true
        );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(crashOnUploadBlobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        inspector = sp.GetRequiredService<ITabularImportInspector>();
        var sweeper = sp.GetRequiredService<ITabularImportSweeper>();

        // Simulate a timeout/failure AFTER storage accepted the upload AND catch-block delete also fails.
        crashOnUploadBlobs.FailDelete = true;

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nORPHAN-1,5\n"));
        var act = () =>
            pipeline
                .StageAsync(
                    new TabularImportStageRequest
                    {
                        ImportType = "items",
                        Format = TabularFormat.Csv,
                        FileName = "orphan.csv",
                        Content = ms,
                    },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<IOException>().WithMessage("*Simulated upload timeout*");

        // The ledger row already existed before bytes hit blob storage, and the catch block cancelled it.
        observedLedgerRowBeforeUpload.Should().BeTrue();
        var pageAfterFail = await inspector.ListAsync(cancellationToken: AbortToken);
        var failedStageRun = pageAfterFail.Items.Should().ContainSingle().Subject;
        failedStageRun.Status.Should().Be(TabularImportStatus.Cancelled);
        (await innerBlobs.ExistsAsync(failedStageRun.StagedBlob, AbortToken)).Should().BeTrue();

        // Once blob storage recovers, ITabularImportSweeper owns and deletes the staged blob promptly.
        crashOnUploadBlobs.FailDelete = false;
        var sweep = await sweeper.SweepExpiredAsync(cancellationToken: AbortToken);
        sweep.DeletedBlobs.Should().Be(1);
        (await innerBlobs.ExistsAsync(failedStageRun.StagedBlob, AbortToken)).Should().BeFalse();
        (await inspector.GetAsync(failedStageRun.ImportId, AbortToken))!.BlobDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_free_caller_supplied_import_id_for_retry_when_upload_fails_and_blob_cleanup_succeeds()
    {
        var innerBlobs = new InMemoryTestBlobStorage();
        var failOnce = true;
        var flakyBlobs = new InterceptingUploadBlobStorage(
            innerBlobs,
            onBeforeUpload: (_, _) => ValueTask.CompletedTask,
            failAfterUploadAccepted: false
        )
        {
            ShouldFailUpload = () =>
            {
                if (!failOnce)
                {
                    return false;
                }

                failOnce = false;
                return true;
            },
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(flakyBlobs);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        const string callerImportId = "caller-supplied-retry-id";

        await using (var firstStream = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nR-1,5\n")))
        {
            var actFirst = () =>
                pipeline
                    .StageAsync(
                        new TabularImportStageRequest
                        {
                            ImportId = callerImportId,
                            ImportType = "items",
                            Format = TabularFormat.Csv,
                            FileName = "retry.csv",
                            Content = firstStream,
                        },
                        AbortToken
                    )
                    .AsTask();
            await actFirst.Should().ThrowAsync<IOException>();
        }

        // Retrying with the exact same caller-supplied ImportId succeeds once the transient upload error clears.
        await using var secondStream = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nR-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportId = callerImportId,
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "retry.csv",
                Content = secondStream,
            },
            AbortToken
        );
        staged.ImportId.Should().Be(callerImportId);
        staged.Status.Should().Be(TabularImportStatus.Staged);
        (await innerBlobs.ExistsAsync(staged.StagedBlob, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_enqueue_fresh_confirm_job_when_prior_confirm_job_was_purged_by_retention()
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
            tabular.ConfigureOptions(o =>
            {
                o.SweepInterval = null;
                o.MaxPreviewTtl = TimeSpan.FromHours(24);
            });
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var jobStore = sp.GetRequiredService<IJobPersistenceProvider>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nJ-PURGED,10\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "purged-job.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        var firstConfirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        var firstJobId = firstConfirm.JobId!.Value;

        // Remove the time job row (simulating JobsRetentionOptions.Failed purging it before idempotency TTL expired).
        await jobStore.RemoveTimeJobsAsync([firstJobId], AbortToken);
        (await jobStore.GetTimeJobByIdAsync(firstJobId, AbortToken)).Should().BeNull();

        // ConfirmAsync must detect the missing job and enqueue a fresh runnable job.
        var resumedConfirm = await pipeline.ConfirmAsync(
            staged.ImportId,
            new TabularImportConfirmRequest
            {
                ExpectedContentSha256 = staged.ContentSha256,
                Mode = TabularConfirmMode.Job,
            },
            AbortToken
        );
        resumedConfirm.JobId.Should().NotBeNull().And.NotBe(firstJobId);
        (await jobStore.GetTimeJobByIdAsync(resumedConfirm.JobId!.Value, AbortToken))!
            .Status.Should()
            .Be(JobStatus.Idle);
    }

    [Fact]
    public async Task should_keep_run_confirming_and_release_lease_when_on_completing_throws_tabular_exception_or_rolls_back_unit()
    {
        var blobs = new InMemoryTestBlobStorage();
        var hookState = new AtomicCompletingHookState
        {
            CustomOnCompleting = (unit, _, attempt) =>
            {
                if (attempt == 1)
                {
                    return ValueTask.FromException(
                        new TabularException(TabularImportsErrors.TabularImportInvalidState("hook", "Busy"))
                    );
                }

                if (attempt == 2)
                {
                    return unit.RollbackAsync();
                }

                return ValueTask.CompletedTask;
            },
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(hookState);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
            tabular.AddExecutionHook<AtomicCompletingExecutionHook>();
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nH-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "hook-edge.csv",
                Content = ms,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // Attempt 1: TabularException from OnCompletingAsync must NOT mark the run Failed; run stays Confirming and lease is released.
        var actFirst = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();
        await actFirst.Should().ThrowAsync<TabularException>();

        var afterTabularEx = await inspector.GetAsync(staged.ImportId, AbortToken);
        afterTabularEx!.Status.Should().Be(TabularImportStatus.Confirming);

        // Attempt 2: calling unitOfWork.RollbackAsync() inside OnCompletingAsync must fail and leave run Confirming.
        var actSecond = () => pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken).AsTask();
        await actSecond.Should().ThrowAsync<InvalidOperationException>();

        var afterRollbackCall = await inspector.GetAsync(staged.ImportId, AbortToken);
        afterRollbackCall!.Status.Should().Be(TabularImportStatus.Confirming);

        // Attempt 3: succeeds immediately (lease was released on both prior failures) and completes atomically.
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        hookState.CompletingAttempts.Should().Be(3);
        hookState.CommittedAudits.Should().Equal(staged.ImportId);
        hookState.PostCommitCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_run_on_completing_hook_atomically_and_rollback_completed_transition_on_failure()
    {
        var blobs = new InMemoryTestBlobStorage();
        var hookState = new AtomicCompletingHookState { FailFirstCompleting = true };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(blobs);
        services.AddSingleton(hookState);
        services.AddHeadlessTabularImports(tabular =>
        {
            tabular.UseInMemory();
            tabular.ConfigureOptions(o => o.SweepInterval = null);
            tabular.AddImportHandler<SimpleItemHandler, SimpleItem>("items");
            tabular.AddExecutionHook<AtomicCompletingExecutionHook>();
        });

        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<ITabularImportPipeline>();
        var inspector = sp.GetRequiredService<ITabularImportInspector>();

        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes("code,qty\nATOM-1,5\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = "items",
                Format = TabularFormat.Csv,
                FileName = "atomic.csv",
                Content = ms,
            },
            AbortToken
        );

        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        // First confirm throws inside OnCompletingAsync -> Completed transition rolls back and run stays Confirming.
        var actFirst = () =>
            pipeline
                .ConfirmAsync(
                    staged.ImportId,
                    new TabularImportConfirmRequest
                    {
                        ExpectedContentSha256 = staged.ContentSha256,
                        Mode = TabularConfirmMode.Inline,
                    },
                    AbortToken
                )
                .AsTask();

        await actFirst.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Simulated OnCompleting failure*");

        var afterFail = await inspector.GetAsync(staged.ImportId, AbortToken);
        afterFail!.Status.Should().Be(TabularImportStatus.Confirming);
        afterFail.CompletedAt.Should().BeNull();
        hookState.CommittedAudits.Should().BeEmpty();
        hookState.PostCommitCalls.Should().Be(0);

        // Retry succeeds -> OnCompletingAsync commits atomically with Completed transition, then OnCompletedAsync runs.
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);
        completed.Status.Should().Be(TabularImportStatus.Completed);
        completed.CompletedAt.Should().NotBeNull();
        hookState.CompletingAttempts.Should().Be(2);
        hookState.CommittedAudits.Should().Equal(staged.ImportId);
        hookState.PostCommitCalls.Should().Be(1);
    }

    private sealed class AtomicCompletingHookState
    {
        public bool FailFirstCompleting { get; set; }
        public Func<Headless.UnitOfWork.IUnitOfWork, TabularImportRun, int, ValueTask>? CustomOnCompleting { get; set; }
        public int CompletingAttempts { get; set; }
        public int PostCommitCalls { get; set; }
        public List<string> CommittedAudits { get; } = [];
    }

    private sealed class AtomicCompletingExecutionHook(AtomicCompletingHookState state) : ITabularImportExecutionHook
    {
        public ValueTask OnCompletingAsync(
            Headless.UnitOfWork.IUnitOfWork unitOfWork,
            TabularImportRun completingRun,
            CancellationToken cancellationToken
        )
        {
            state.CompletingAttempts++;
            unitOfWork.OnCompleted(() =>
            {
                state.CommittedAudits.Add(completingRun.ImportId);
                return ValueTask.CompletedTask;
            });

            if (state.CustomOnCompleting is { } custom)
            {
                return custom(unitOfWork, completingRun, state.CompletingAttempts);
            }

            if (state.FailFirstCompleting)
            {
                state.FailFirstCompleting = false;
                return ValueTask.FromException(new InvalidOperationException("Simulated OnCompleting failure."));
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnCompletedAsync(TabularImportRun run, CancellationToken cancellationToken)
        {
            state.PostCommitCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InterceptingUploadBlobStorage(
        InMemoryTestBlobStorage inner,
        Func<BlobLocation, CancellationToken, ValueTask> onBeforeUpload,
        bool failAfterUploadAccepted
    ) : IBlobStorage
    {
        public bool FailDelete { get; set; }
        public Func<bool>? ShouldFailUpload { get; set; }

        public bool RequiresContainerProvisioning => inner.RequiresContainerProvisioning;

        public async ValueTask UploadAsync(
            BlobLocation location,
            Stream content,
            string? contentType = null,
            IReadOnlyDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default
        )
        {
            await onBeforeUpload(location, cancellationToken).ConfigureAwait(false);
            await inner.UploadAsync(location, content, contentType, metadata, cancellationToken).ConfigureAwait(false);
            if (failAfterUploadAccepted || ShouldFailUpload?.Invoke() == true)
            {
                throw new IOException("Simulated upload timeout after storage accepted bytes.");
            }
        }

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkUploadAsync(
            string container,
            IReadOnlyCollection<BlobUploadRequest> blobs,
            CancellationToken cancellationToken = default
        ) => inner.BulkUploadAsync(container, blobs, cancellationToken);

        public ValueTask<bool> DeleteAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
            FailDelete
                ? ValueTask.FromException<bool>(new IOException("Simulated delete failure."))
                : inner.DeleteAsync(location, cancellationToken);

        public ValueTask<IReadOnlyList<BlobBulkResult>> BulkDeleteAsync(
            string container,
            IReadOnlyCollection<string> paths,
            CancellationToken cancellationToken = default
        ) => inner.BulkDeleteAsync(container, paths, cancellationToken);

        public ValueTask<int> DeleteAllAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            inner.DeleteAllAsync(query, cancellationToken);

        public ValueTask<bool> MoveAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => inner.MoveAsync(source, destination, cancellationToken);

        public ValueTask<bool> CopyAsync(
            BlobLocation source,
            BlobLocation destination,
            CancellationToken cancellationToken = default
        ) => inner.CopyAsync(source, destination, cancellationToken);

        public ValueTask<bool> ExistsAsync(BlobLocation location, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(location, cancellationToken);

        public ValueTask<BlobDownloadResult?> OpenReadStreamAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => inner.OpenReadStreamAsync(location, cancellationToken);

        public ValueTask<BlobInfo?> GetBlobInfoAsync(
            BlobLocation location,
            CancellationToken cancellationToken = default
        ) => inner.GetBlobInfoAsync(location, cancellationToken);

        public ValueTask<BlobPage> ListAsync(BlobQuery query, CancellationToken cancellationToken = default) =>
            inner.ListAsync(query, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RecordingLogger<T>(List<int> eventIds) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => eventIds.Add(eventId.Id);
    }
}
