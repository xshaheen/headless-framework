// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Context;
using Headless.MultiTenancy;

namespace Tests;

public sealed class RelationalExplicitAuditLogEntryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_use_the_clock_only_for_events_without_a_timestamp(bool historical)
    {
        var clock = Substitute.For<TimeProvider>();
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        clock.GetUtcNow().Returns(now);
        var original = new DateTimeOffset(2012, 1, 1, 1, 0, 0, TimeSpan.FromHours(3));
        var request = new AuditLogWriteRequest
        {
            Action = "order.read",
            CreatedAt = historical ? original : null,
            Data = new(StringComparer.Ordinal) { ["Contact"] = new { Email = "private" } },
        };

        var entry = RelationalExplicitAuditLogEntry.Create(
            request,
            new NullCurrentUser(),
            new NullCurrentTenant(),
            new ActivityCorrelationIdProvider(),
            clock,
            new AuditLogOptions { SensitiveDataKeys = { "contact" } },
            clientInfo: null
        );

        entry.CreatedAt.Should().Be(historical ? original : now);
        entry.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
        entry.NewValues!["Contact"].Should().Be("***");
    }
}
