// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Urls;

namespace Headless.Payments.Paymob.CashIn;

internal partial class PaymobCashInBroker
{
    public async Task<PaymobCashInResult<CashInOrdersPage>> GetOrdersPageAsync(
        CashInOrdersPageRequest? request = null,
        CancellationToken cancellationToken = default
    )
    {
        var requestUrl = Url.Combine(Options.ApiBaseUrl, "ecommerce/orders");

        if (request is not null)
        {
            requestUrl = requestUrl.SetQueryParams(request.Query);
        }

        return await _GetWithBearerAuthAsync<CashInOrdersPage>(requestUrl, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PaymobCashInResult<CashInOrder>> GetOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(orderId);

        var requestUrl = new Url(Options.ApiBaseUrl)
            .AppendPathSegments("ecommerce", "orders")
            .AppendPathSegment(orderId, fullyEncode: true);

        return await _GetWithBearerAuthAsync<CashInOrder>(requestUrl, cancellationToken).ConfigureAwait(false);
    }
}
