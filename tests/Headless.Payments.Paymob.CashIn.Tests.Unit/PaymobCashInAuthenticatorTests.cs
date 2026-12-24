// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public sealed partial class PaymobCashInAuthenticatorTests(PaymobCashInFixture fixture)
    : IClassFixture<PaymobCashInFixture>
{
    private static readonly DateTimeOffset _ClockStart = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    protected override Faker Faker { get; set; } = CashInTestData.CreateFaker();
}
