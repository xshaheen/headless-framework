// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Notifications;
using Headless.Testing.Tests;

namespace Tests;

public sealed class NotificationSendCursorTests : TestBase
{
    [Fact]
    public void should_round_trip_a_keyset_position_preserving_utc_instant_and_guid()
    {
        // given
        var position = new NotificationLedgerPosition
        {
            CreatedAt = new DateTimeOffset(2026, 11, 27, 9, 45, 12, 345, TimeSpan.FromHours(2)),
            Id = Guid.Parse("01950000-0000-7000-8000-000000000042"),
        };

        // when
        var encoded = NotificationSendCursor.Encode(position);
        var ok = NotificationSendCursor.TryDecode(encoded, out var decoded);

        // then
        ok.Should().BeTrue();
        decoded.Should().Be(position);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v2.abc")]
    [InlineData("v1.not-valid-base64!")]
    [InlineData("v1.W10")] // []
    [InlineData("v1.WyJub3QtYS1kYXRlIiwiMDE5NTAwMDAtMDAwMC03MDAwLTgwMDAtMDAwMDAwMDAwMDAxIl0")] // bad date
    [InlineData("v1.WyIyMDI2LTExLTI3VDA5OjQ1OjAwLjAwMDAwMDBaIiwiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAwIl0")] // empty guid
    [InlineData("v1.WyIyMDI2LTExLTI3VDA5OjQ1OjAwLjAwMDAwMDAiLCIwMTk1MDAwMC0wMDAwLTcwMDAtODAwMC0wMDAwMDAwMDAwMDEiXQ")] // offset-less timestamp
    public void should_reject_malformed_or_empty_cursors(string value)
    {
        NotificationSendCursor.TryDecode(value, out _).Should().BeFalse();
    }
}
