// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;

namespace Tests;

public sealed class AuditLogStampActorIntegrationTests : TestBase
{
    [Fact]
    public async Task should_record_the_signed_in_user_in_the_audit_log_when_the_stamp_actor_is_changed_to_none()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        await using var scope = sp.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var stampActor = scope.ServiceProvider.GetRequiredService<ICurrentStampActor>();
        var note = new ImportedNote { Id = Guid.NewGuid(), Name = "imported" };

        // when
        using (stampActor.Change(StampActor.None))
        {
            db.ImportedNotes.Add(note);
            await db.SaveChangesAsync(AbortToken);
        }

        db.ChangeTracker.Clear();

        // then
        var saved = await db.ImportedNotes.SingleAsync(AbortToken);
        saved.CreatedById.Should().BeNull();
        saved.CreatedAt.Should().Be(AuditIntegrationFixture.Now);
        var entry = await db.Set<AuditLogEntry>().SingleAsync(AbortToken);
        entry.EntityId.Should().Be(note.Id.ToString());
        entry.UserId.Should().Be(AuditIntegrationFixture.UserId, "the audit log records who ran the operation");
    }
}
