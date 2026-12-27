// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;

namespace Headless.Payments.Paymob.CashOut;

/// <summary>Describes a rejected or unknown Paymob CashOut outcome.</summary>
/// <param name="Message">A human-readable summary for logs. It never contains the response body.</param>
/// <param name="StatusCode">The HTTP status Paymob answered with, or <see langword="null"/> when no response arrived.</param>
/// <param name="Body">The raw response body, when one arrived and was readable. It may carry recipient data.</param>
/// <param name="Exception">The transport, timeout, or parsing fault behind the outcome, when there was one.</param>
public sealed record PaymobCashOutResultError(
    string Message,
    HttpStatusCode? StatusCode = null,
    string? Body = null,
    Exception? Exception = null
)
{
    // Omit raw Body from ToString() because it may carry recipient PII or tokens.
    public override string ToString()
    {
        var bodyState = Body is null ? "<null>" : "[redacted]";
        return $"{nameof(PaymobCashOutResultError)} {{ Message = {Message}, StatusCode = {StatusCode}, Body = {bodyState}, Exception = {Exception?.GetType().Name} }}";
    }
}
