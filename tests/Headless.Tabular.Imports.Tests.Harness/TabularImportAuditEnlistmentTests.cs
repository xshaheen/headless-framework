// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.AuditLog;
using Headless.Blobs;
using Headless.EntityFramework;
using Headless.Hosting.Schema;
using Headless.Tabular;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

/// <summary>
/// An EF Core audit row written from <see cref="ITabularImportExecutionHook.OnCompletingAsync" /> commits and rolls back
/// with the run's completion, although the import store's unit runs on its own ADO.NET transaction.
/// </summary>
public abstract class TabularImportAuditEnlistmentTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IEntityFrameworkTabularImportFixture
{
    private const string _ImportType = "catalog.products";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_commit_and_roll_back_an_ef_audit_row_with_run_completion(bool retryOnFailure)
    {
        // given
        await using var services = await _CreateServicesAsync(retryOnFailure);
        var pipeline = services.GetRequiredService<ITabularImportPipeline>();
        var inspector = services.GetRequiredService<ITabularImportInspector>();
        var laterHook = services.GetRequiredService<LaterHookState>();
        var staged = await _StageAndPreviewAsync(pipeline);
        laterHook.Fails = true;

        // when - a hook after the audit hook throws
        var confirm = () =>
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

        // then - neither the completion nor the audit row is durable
        await confirm.Should().ThrowAsync<InvalidOperationException>().WithMessage(LaterHook.Message);
        (await inspector.GetAsync(staged.ImportId, AbortToken))!.Status.Should().Be(TabularImportStatus.Confirming);
        (await _CountAuditRowsAsync(services, staged.ImportId)).Should().Be(0);

        // when - the retried confirm runs both hooks to the end
        laterHook.Fails = false;
        var completed = await pipeline.ExecuteConfirmAsync(staged.ImportId, AbortToken);

        // then - both are durable, and the row exists once
        completed.Status.Should().Be(TabularImportStatus.Completed);
        (await _CountAuditRowsAsync(services, staged.ImportId)).Should().Be(1);
    }

    private async Task<ServiceProvider> _CreateServicesAsync(bool retryOnFailure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IBlobStorage>(new InMemoryTestBlobStorage());
        services.AddSingleton<LaterHookState>();
        services.AddHeadlessDbContext<TabularAuditDbContext>(options =>
            fixture.ConfigureDbContext(options, retryOnFailure)
        );
        services.AddHeadlessAuditLog(audit =>
        {
            audit.ConfigureStorage(storage =>
            {
                storage.Schema = TabularAuditDbContext.Schema;
                storage.TableName = TabularAuditDbContext.AuditTable;
            });
            audit.UseEntityFramework<TabularAuditDbContext>();
        });
        services.AddHeadlessTabularImports(tabular =>
        {
            fixture.ConfigureTabular(tabular);
            tabular.ConfigureOptions(options => options.SweepInterval = null);
            tabular.AddImportHandler<SkuImportHandler, string>(_ImportType);
            tabular.AddExecutionHook<AuditHook>();
            tabular.AddExecutionHook<LaterHook>();
        });

        var provider = services.BuildServiceProvider();
        await new SchemaRunner(provider.GetServices<SchemaContribution>()).ApplyAsync(AbortToken);
        await fixture.ResetAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TabularAuditDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            $"DROP TABLE IF EXISTS {TabularAuditDbContext.Schema}.{TabularAuditDbContext.AuditTable};",
            AbortToken
        );
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);

        return provider;
    }

    private static async Task<TabularImportRun> _StageAndPreviewAsync(ITabularImportPipeline pipeline)
    {
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("sku,price\nAUDIT-1,5.00\n"));
        var staged = await pipeline.StageAsync(
            new TabularImportStageRequest
            {
                ImportType = _ImportType,
                Format = TabularFormat.Csv,
                FileName = "rows.csv",
                Content = content,
            },
            AbortToken
        );
        await pipeline.PreviewAsync(staged.ImportId, cancellationToken: AbortToken);

        return staged;
    }

    private static async Task<int> _CountAuditRowsAsync(ServiceProvider services, string importId)
    {
        // A context of its own reads on its own connection, which sees only committed rows.
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TabularAuditDbContext>();

        return await db.Set<AuditLogEntry>().CountAsync(entry => entry.EntityId == importId, AbortToken);
    }

    private sealed class SkuImportHandler : ITabularImportHandler<string>
    {
        public string ImportType => _ImportType;

        public ValueTask<TabularImportValidationResult<string>> ParseAndValidateAsync(
            TabularRow row,
            CultureInfo culture,
            CancellationToken cancellationToken
        )
        {
            var sku = row.GetString("sku")!;

            return ValueTask.FromResult(TabularImportValidationResult<string>.Valid(sku, sku));
        }

        public ValueTask<IReadOnlyDictionary<string, TabularRowOutcome>> ClassifyBatchAsync(
            IReadOnlyList<TabularImportRowMatch<string>> rows,
            CancellationToken cancellationToken
        ) =>
            ValueTask.FromResult<IReadOnlyDictionary<string, TabularRowOutcome>>(
                rows.ToDictionary(row => row.MatchKey, _ => TabularRowOutcome.New, StringComparer.Ordinal)
            );

        public ValueTask CommitChunkAsync(TabularImportChunk<string> chunk, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class LaterHookState
    {
        public bool Fails { get; set; }
    }

    private sealed class AuditHook(IAuditLog<TabularAuditDbContext> auditLog) : ITabularImportExecutionHook
    {
        public async ValueTask OnCompletingAsync(
            IUnitOfWork unitOfWork,
            TabularImportRun completingRun,
            CancellationToken cancellationToken
        )
        {
            await auditLog.LogAsync(
                unitOfWork,
                new AuditLogWriteRequest { Action = "import.completed", EntityId = completingRun.ImportId },
                cancellationToken
            );
        }
    }

    private sealed class LaterHook(LaterHookState state) : ITabularImportExecutionHook
    {
        public const string Message = "Simulated later hook failure.";

        public ValueTask OnCompletingAsync(
            IUnitOfWork unitOfWork,
            TabularImportRun completingRun,
            CancellationToken cancellationToken
        ) => state.Fails ? throw new InvalidOperationException(Message) : ValueTask.CompletedTask;
    }
}

public sealed class TabularAuditDbContext(DbContextOptions<TabularAuditDbContext> options) : HeadlessDbContext(options)
{
    // Lowercase, so the unquoted names in the reset statement mean the same table on both engines.
    public const string Schema = "tabular_audit";
    public const string AuditTable = "audit_log_entries";

    public override string DefaultSchema => Schema;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ConfigureHeadlessAuditLog(this);
    }
}
