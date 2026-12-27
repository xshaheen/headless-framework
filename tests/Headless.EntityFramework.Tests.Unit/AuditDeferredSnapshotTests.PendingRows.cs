// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// Removed, replaced, and re-added rows are still pending while the save that writes the deferred audit rows runs. That
// save must neither write them again nor lose what a later retry needs.
public sealed partial class AuditDeferredSnapshotTests
{
    private static readonly Dictionary<string, Action<SnapshotDbContext, Invoice>> _InvoiceChanges = new(
        StringComparer.Ordinal
    )
    {
        ["child deleted"] = (db, invoice) => db.Remove(invoice.FirstNote),
        ["child deleted and added again under its key"] = (db, invoice) => db.Add(_ReplaceFirstNote(db, invoice)),
        ["child deleted and updated again under its key"] = (db, invoice) => db.Update(_ReplaceFirstNote(db, invoice)),
        ["owned row removed"] = (_, invoice) =>
            invoice.Lines.RemoveAll(line => string.Equals(line.Sku, "a", StringComparison.Ordinal)),
        ["owned value replaced"] = (_, invoice) => invoice.BillTo = new InvoiceAddress { City = "Giza" },
        ["nested owned value replaced"] = (_, invoice) =>
            invoice.BillTo = new InvoiceAddress
            {
                City = "Giza",
                Region = new InvoiceRegion { Code = "GZ" },
            },
        ["owned value removed"] = (_, invoice) => invoice.BillTo = null,
        ["collection element changed"] = (_, invoice) => invoice.Tags[0].Name = "urgent",
        ["aggregate deleted"] = (db, invoice) => db.Remove(invoice),
        ["aggregate changed and deleted"] = (db, invoice) =>
        {
            invoice.Number = "INV-2";
            invoice.Tags.RemoveAt(0);
            db.Remove(invoice);
        },
        ["aggregate deleted and added again under its key"] = (db, invoice) =>
        {
            db.Remove(invoice);
            db.Add(
                new Invoice
                {
                    Id = invoice.Id,
                    Number = "INV-3",
                    BillTo = new InvoiceAddress
                    {
                        City = "Luxor",
                        Region = new InvoiceRegion { Code = "LX" },
                    },
                    Lines = { new InvoiceLine { Sku = "z" } },
                    Tags = [new InvoiceTag { Name = "new" }],
                }
            );
        },
        ["everything at once"] = (db, invoice) =>
        {
            db.Remove(invoice.FirstNote);
            invoice.Number = "INV-4";
            invoice.BillTo = new InvoiceAddress
            {
                City = "Giza",
                Region = new InvoiceRegion { Code = "GZ" },
            };
            invoice.Lines.RemoveAll(line => string.Equals(line.Sku, "a", StringComparison.Ordinal));
            invoice.Lines.Add(new InvoiceLine { Sku = "c" });
            invoice.Tags[0].Name = "urgent";
            invoice.Tags.RemoveAt(1);
        },
    };

    public static TheoryData<string> InvoiceChanges => [.. _InvoiceChanges.Keys];

    [Theory]
    [MemberData(nameof(InvoiceChanges))]
    public async Task should_store_the_deferred_audit_row_and_the_pending_change_once(string change)
    {
        // given
        await using var harness = await Harness.CreateAsync();
        await _SeedInvoiceAsync(harness);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var receipt = await _ApplyAsync(db, change);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        (await _ReadInvoicesAsync(harness)).Should().Be(await _StoreWithoutAuditRowsAsync(change));
        (await _ReadReceiptAuditIdsAsync(harness)).Should().Equal(receipt.Id.ToString(CultureInfo.InvariantCulture));
        db.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(InvoiceChanges))]
    public async Task should_store_the_pending_change_when_the_save_is_repeated_after_a_rollback(string change)
    {
        // given
        await using var harness = await Harness.CreateAsync();
        await _SeedInvoiceAsync(harness);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var receipt = await _ApplyAsync(db, change);

        // when — a retrying caller keeps the changes pending until its transaction has committed
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, AbortToken);
            await transaction.RollbackAsync(AbortToken);
        }

        // Another row takes the rolled-back key. SQLite would hand it out again; a sequence or an identity column never
        // does.
        await db.Database.ExecuteSqlRawAsync("""INSERT INTO "Receipts" ("Reference") VALUES ('REC-0')""", AbortToken);
        await db.SaveChangesAsync(AbortToken);

        // then
        (await _ReadInvoicesAsync(harness)).Should().Be(await _StoreWithoutAuditRowsAsync(change));
        (await _ReadReceiptAuditIdsAsync(harness)).Should().Equal(receipt.Id.ToString(CultureInfo.InvariantCulture));
        db.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Fact]
    public async Task should_not_update_a_deleted_row_when_an_interceptor_detects_changes_during_the_audit_save()
    {
        // given
        await using var harness = await Harness.CreateAsync(configure: options =>
            options.AddInterceptors(new DetectingInterceptor())
        );
        await _SeedInvoiceAsync(harness);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var invoice = await db.Invoices.Include(x => x.Notes).SingleAsync(AbortToken);
        var note = invoice.FirstNote;
        note.Text = "changed before it was deleted";
        db.Remove(note);
        db.Receipts.Add(new GeneratedReceipt { Reference = "REC-1" });

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        (await _ReadInvoicesAsync(harness)).Should().Be(await _StoreWithoutAuditRowsAsync("child deleted"));
        (await _ReadReceiptAuditIdsAsync(harness)).Should().ContainSingle();
    }

    private static InvoiceNote _ReplaceFirstNote(SnapshotDbContext db, Invoice invoice)
    {
        var old = invoice.FirstNote;
        db.Remove(old);

        var replacement = new InvoiceNote { Id = old.Id, Text = "first, again" };
        var entry = db.Entry(replacement);
        entry.Property("InvoiceId").CurrentValue = invoice.Id;
        entry.Property("Author").CurrentValue = "grace";
        entry.Property("Revision").CurrentValue = "r1";

        return replacement;
    }

    private static async Task<GeneratedReceipt> _ApplyAsync(SnapshotDbContext db, string change)
    {
        var invoice = await db.Invoices.Include(x => x.Notes).SingleAsync(AbortToken);
        _InvoiceChanges[change](db, invoice);

        // Its key comes from the database, so its audit row waits for the second save.
        var receipt = new GeneratedReceipt { Reference = "REC-1" };
        db.Receipts.Add(receipt);

        return receipt;
    }

    private static async Task _SeedInvoiceAsync(Harness harness)
    {
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var invoice = new Invoice
        {
            Id = new Guid("0198f1c0-0000-7000-8000-000000000001"),
            Number = "INV-1",
            BillTo = new InvoiceAddress
            {
                City = "Cairo",
                Region = new InvoiceRegion { Code = "CA" },
            },
            Lines =
            {
                new InvoiceLine { Sku = "a" },
                new InvoiceLine { Sku = "b" },
            },
            Notes =
            {
                new InvoiceNote { Id = new Guid("0198f1c0-0000-7000-8000-000000000002"), Text = "first" },
                new InvoiceNote { Id = new Guid("0198f1c0-0000-7000-8000-000000000003"), Text = "second" },
            },
            Tags = [new InvoiceTag { Name = "open" }, new InvoiceTag { Name = "export" }],
        };
        db.Add(invoice);

        foreach (var note in invoice.Notes)
        {
            db.Entry(note).Property("Author").CurrentValue = "ada";
            db.Entry(note).Property("Revision").CurrentValue = "r1";
        }

        await db.SaveChangesAsync(AbortToken);
    }

    private static async Task<string> _StoreWithoutAuditRowsAsync(string change)
    {
        await using var harness = await Harness.CreateAsync(writesAuditRows: false);
        await _SeedInvoiceAsync(harness);
        var seeded = await _ReadInvoicesAsync(harness);
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        await _ApplyAsync(db, change);
        await db.SaveChangesAsync(AbortToken);

        var stored = await _ReadInvoicesAsync(harness);
        stored.Should().NotBe(seeded, "the change must reach the database for the comparison to mean anything");

        return stored;
    }

    private static async Task<string> _ReadInvoicesAsync(Harness harness)
    {
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();
        var invoices = await db.Invoices.AsNoTracking().ToListAsync(AbortToken);
        var notes = await db.Set<InvoiceNote>()
            .OrderBy(note => note.Id)
            .Select(note => note.Text + " by " + EF.Property<string>(note, "Author"))
            .ToListAsync(AbortToken);

        var descriptions = invoices.Select(invoice =>
            string.Join(
                "; ",
                invoice.Number,
                $"{invoice.BillTo?.City ?? "no city"} {invoice.BillTo?.Region?.Code ?? "no region"}",
                "lines " + string.Join(", ", invoice.Lines.Select(line => line.Sku).Order(StringComparer.Ordinal)),
                "tags " + string.Join(", ", invoice.Tags.Select(tag => tag.Name))
            )
        );

        return string.Join(" | ", [.. descriptions, "notes " + string.Join(", ", notes)]);
    }

    private static async Task<List<string>> _ReadReceiptAuditIdsAsync(Harness harness)
    {
        await using var scope = harness.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SnapshotDbContext>();

        return await db
            .AuditRows.Where(row => row.EntityType == typeof(GeneratedReceipt).FullName)
            .Select(row => row.EntityId)
            .ToListAsync(AbortToken);
    }

    public sealed class Invoice : Entity<Guid>
    {
        public string Number { get; set; } = "";
        public InvoiceAddress? BillTo { get; set; }
        public List<InvoiceLine> Lines { get; } = [];
        public List<InvoiceNote> Notes { get; } = [];
        public List<InvoiceTag> Tags { get; set; } = [];

        public InvoiceNote FirstNote =>
            Notes.Single(note => string.Equals(note.Text, "first", StringComparison.Ordinal));
    }

    public sealed class InvoiceAddress
    {
        public string City { get; set; } = "";
        public InvoiceRegion? Region { get; set; }
    }

    public sealed class InvoiceRegion
    {
        public string Code { get; set; } = "";
    }

    public sealed class InvoiceLine
    {
        public string Sku { get; set; } = "";
    }

    public sealed class InvoiceNote
    {
        public Guid Id { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class InvoiceTag
    {
        public string Name { get; set; } = "";
    }

    private sealed class DetectingInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            eventData.Context!.ChangeTracker.DetectChanges();

            return ValueTask.FromResult(result);
        }
    }
}
