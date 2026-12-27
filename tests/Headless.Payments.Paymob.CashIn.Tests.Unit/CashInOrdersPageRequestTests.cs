// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Payments.Paymob.CashIn;

namespace Tests;

public sealed class CashInOrdersPageRequestTests
{
    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public void should_send_the_live_filter_as_is_live(bool isLive, string expected)
    {
        // when
        var request = CashInOrdersPageRequest.Create.WithIsLive(isLive);

        // then
        request.Query.Should().ContainKey("is_live").WhoseValue.Should().Be(expected);
        request.Query.Should().NotContainKey("transaction_id");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_index_and_page_size(int invalid)
    {
        var ordersIndex = () => CashInOrdersPageRequest.Create.WithIndex(invalid);
        var ordersSize = () => CashInOrdersPageRequest.Create.WithPageSize(invalid);
        var txIndex = () => CashInTransactionsPageRequest.Create.WithIndex(invalid);
        var txSize = () => CashInTransactionsPageRequest.Create.WithPageSize(invalid);

        ordersIndex.Should().Throw<ArgumentOutOfRangeException>();
        ordersSize.Should().Throw<ArgumentOutOfRangeException>();
        txIndex.Should().Throw<ArgumentOutOfRangeException>();
        txSize.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_blank_id_filters(string? blank)
    {
        var ordersById = () => CashInOrdersPageRequest.Create.WithOrderId(blank!);
        var ordersByMerchant = () => CashInOrdersPageRequest.Create.WithMerchantOrderId(blank!);
        var txByOrder = () => CashInTransactionsPageRequest.Create.WithOrderId(blank!);
        var txByMerchant = () => CashInTransactionsPageRequest.Create.WithMerchantOrderId(blank!);
        var txById = () => CashInTransactionsPageRequest.Create.WithTransactionId(blank!);
        var txByIntegration = () => CashInTransactionsPageRequest.Create.WithIntegrationId(blank!);

        ordersById.Should().Throw<ArgumentException>();
        ordersByMerchant.Should().Throw<ArgumentException>();
        txByOrder.Should().Throw<ArgumentException>();
        txByMerchant.Should().Throw<ArgumentException>();
        txById.Should().Throw<ArgumentException>();
        txByIntegration.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_validate_amount_filters_and_clear_stale_opposite_bounds()
    {
        // given - negative bounds and inverted bounds throw ArgumentOutOfRangeException consistently
        var negativeOrderFrom = () => CashInOrdersPageRequest.Create.WithAmountFilter(-1, null);
        var negativeOrderTo = () => CashInOrdersPageRequest.Create.WithPaidAmountFilter(null, -1);
        var invertedTx = () => CashInTransactionsPageRequest.Create.WithAmountFilter(200, 100);
        var negativeTx = () => CashInTransactionsPageRequest.Create.WithAmountFilter(-1, 100);

        negativeOrderFrom.Should().Throw<ArgumentOutOfRangeException>();
        negativeOrderTo.Should().Throw<ArgumentOutOfRangeException>();
        invertedTx.Should().Throw<ArgumentException>();
        negativeTx.Should().Throw<ArgumentOutOfRangeException>();

        // when - replacing an upper bound with a lower bound clears the stale upper bound
        var orders = CashInOrdersPageRequest.Create.WithAmountFilter(null, 100).WithAmountFilter(500, null);
        var paidOrders = CashInOrdersPageRequest.Create.WithPaidAmountFilter(null, 100).WithPaidAmountFilter(500, null);
        var tx = CashInTransactionsPageRequest.Create.WithAmountFilter(null, 100).WithAmountFilter(500, null);

        // then
        orders.Query.Should().ContainKey("amount_from").WhoseValue.Should().Be("500");
        orders.Query.Should().NotContainKey("amount_to");
        paidOrders.Query.Should().ContainKey("paid_amount_from").WhoseValue.Should().Be("500");
        paidOrders.Query.Should().NotContainKey("paid_amount_to");
        tx.Query.Should().ContainKey("amount_from").WhoseValue.Should().Be("500");
        tx.Query.Should().NotContainKey("amount_to");
    }
}
