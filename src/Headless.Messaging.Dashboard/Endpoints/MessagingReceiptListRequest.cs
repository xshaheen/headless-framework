// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Dashboard;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// The query of the operator ledger: <c>?actor=&amp;targetKind=&amp;operationType=&amp;from=&amp;before=&amp;after=&amp;limit=</c>.
/// </summary>
/// <remarks><c>after</c> is the <c>nextCursor</c> an earlier page returned.</remarks>
internal sealed record MessagingReceiptListRequest
{
    public string? Actor { get; init; }

    public string? TargetKind { get; init; }

    public string? OperationType { get; init; }

    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? Before { get; init; }

    public string? After { get; init; }

    public int? Limit { get; init; }
}

/// <summary>Refuses a ledger query that names a target kind, an operation type, or a cursor the ledger does not know.</summary>
internal sealed class MessagingReceiptListRequestValidator : AbstractValidator<MessagingReceiptListRequest>
{
    /// <summary>The validator holds no state, so every ledger read shares one.</summary>
    public static MessagingReceiptListRequestValidator Instance { get; } = new();

    public MessagingReceiptListRequestValidator()
    {
        RuleFor(static request => request.TargetKind)
            .Must(static kind =>
                string.IsNullOrEmpty(kind)
                || DashboardValidation.ParseEnum<MessagingOperationTargetKind>(kind) is not null
            )
            .WithMessage(static request => $"'{request.TargetKind}' is not an operation target kind.");

        RuleFor(static request => request.OperationType)
            .Must(static type =>
                string.IsNullOrEmpty(type) || DashboardValidation.ParseEnum<MessagingOperationType>(type) is not null
            )
            .WithMessage(static request => $"'{request.OperationType}' is not an operation type.");

        RuleFor(static request => request.After)
            .Must(static after => ReceiptListCursor.TryParse(after, out _))
            .WithMessage("after is not a cursor this list returned.");
    }
}
