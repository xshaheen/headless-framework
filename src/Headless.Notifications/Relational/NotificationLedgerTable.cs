// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Notifications;

/// <summary>
/// The send-ledger table, generation sequence, and column names shared by the relational store and every SQL
/// provider's schema contribution: snake_case on PostgreSQL, PascalCase on SQL Server.
/// </summary>
internal sealed class NotificationLedgerTable
{
    public NotificationLedgerTable(ISqlDialect dialect, string schema)
    {
        Schema = schema;
        TableName = dialect.Name("NotificationSends");
        SequenceName = dialect.Name("NotificationSendGenerations");
        Table = dialect.Qualify(schema, TableName);
        Sequence = dialect.Qualify(schema, SequenceName);

        string column(string pascal) => dialect.Quote(dialect.Name(pascal));

        LeaseColumns = new FencedRowColumns
        {
            Generation = dialect.Name("LeaseGeneration"),
            State = dialect.Name("LeaseState"),
            ExpiresAt = dialect.Name("LeaseExpiresAt"),
            Holder = dialect.Name("LeaseHolder"),
            TakeoverCount = dialect.Name("LeaseTakeoverCount"),
        };

        Id = column("Id");
        TenantId = column("TenantId");
        EventId = column("EventId");
        NotificationType = column("NotificationType");
        TemplateCode = column("TemplateCode");
        Channel = column("Channel");
        RecipientKind = column("RecipientKind");
        RecipientId = column("RecipientId");
        Locale = column("Locale");
        SendStatus = column("SendStatus");
        DeliveryStatus = column("DeliveryStatus");
        DenialReason = column("DenialReason");
        ProviderMessageId = column("ProviderMessageId");
        CallbackToken = column("CallbackToken");
        FailureKind = column("FailureKind");
        FailureError = column("FailureError");
        AttemptCount = column("AttemptCount");
        CreatedAt = column("CreatedAt");
        UpdatedAt = column("UpdatedAt");
        SentAt = column("SentAt");
        DeliveredAt = column("DeliveredAt");
        LastCallbackAt = column("LastCallbackAt");
        ExpiresAt = column("ExpiresAt");
        SenderName = column("SenderName");
        IsCritical = column("IsCritical");
        FailureCode = column("FailureCode");
        DeliveryFailureCode = column("DeliveryFailureCode");
        ReferenceKind = column("ReferenceKind");
        ReferenceId = column("ReferenceId");
        RaisedFailures = column("RaisedFailures");
        PendingFailures = column("PendingFailures");
        FailureOccurredAt = column("FailureOccurredAt");
        DueAt = column("DueAt");
        CancelRequested = column("CancelRequested");
        LeaseGeneration = dialect.Quote(LeaseColumns.Generation);
        LeaseState = dialect.Quote(LeaseColumns.State);
        LeaseExpiresAt = dialect.Quote(LeaseColumns.ExpiresAt);
        LeaseHolder = dialect.Quote(LeaseColumns.Holder);
        LeaseTakeoverCount = dialect.Quote(LeaseColumns.TakeoverCount);

        IdKeyColumns = [new(Id, "SendId")];
        NaturalKeyColumns =
        [
            new(TenantId, "TenantId"),
            new(EventId, "EventId"),
            new(Channel, "Channel"),
            new(RecipientKind, "RecipientKind"),
            new(RecipientId, "RecipientId"),
        ];
        LeaseKey = FencedRowKey<Guid>.Scalar(dialect.Name("Id"), SqlColumnType.Guid);

        AllSelectColumns =
        [
            Id,
            TenantId,
            EventId,
            NotificationType,
            TemplateCode,
            Channel,
            RecipientKind,
            RecipientId,
            Locale,
            SendStatus,
            DeliveryStatus,
            DenialReason,
            ProviderMessageId,
            CallbackToken,
            FailureKind,
            FailureError,
            AttemptCount,
            CreatedAt,
            UpdatedAt,
            SentAt,
            DeliveredAt,
            LastCallbackAt,
            ExpiresAt,
            LeaseGeneration,
            LeaseState,
            LeaseExpiresAt,
            LeaseHolder,
            LeaseTakeoverCount,
            SenderName,
            IsCritical,
            FailureCode,
            DeliveryFailureCode,
            ReferenceKind,
            ReferenceId,
            DueAt,
        ];
    }

    public string Schema { get; }

    public string TableName { get; }

    public string SequenceName { get; }

    public string Table { get; }

    public string Sequence { get; }

    public string Id { get; }

    public string TenantId { get; }

    public string EventId { get; }

    public string NotificationType { get; }

    public string TemplateCode { get; }

    public string Channel { get; }

    public string RecipientKind { get; }

    public string RecipientId { get; }

    public string Locale { get; }

    public string SendStatus { get; }

    public string DeliveryStatus { get; }

    public string DenialReason { get; }

    public string ProviderMessageId { get; }

    public string CallbackToken { get; }

    public string FailureKind { get; }

    public string FailureError { get; }

    public string AttemptCount { get; }

    public string CreatedAt { get; }

    public string UpdatedAt { get; }

    public string SentAt { get; }

    public string DeliveredAt { get; }

    public string LastCallbackAt { get; }

    public string ExpiresAt { get; }

    public string SenderName { get; }

    public string IsCritical { get; }

    public string FailureCode { get; }

    public string DeliveryFailureCode { get; }

    public string ReferenceKind { get; }

    public string ReferenceId { get; }

    /// <summary>The bits of every failure kind the send ever raised for the application's handler.</summary>
    public string RaisedFailures { get; }

    /// <summary>The bits of the raised kinds that are still to be queued.</summary>
    public string PendingFailures { get; }

    /// <summary>When the earliest waiting kind occurred.</summary>
    public string FailureOccurredAt { get; }

    /// <summary>When a waiting send may go out; a release for a retry moves it to the time of the release.</summary>
    public string DueAt { get; }

    /// <summary>Whether the send's cancellation was asked for while an attempt held it.</summary>
    public string CancelRequested { get; }

    public string LeaseGeneration { get; }

    public string LeaseState { get; }

    public string LeaseExpiresAt { get; }

    public string LeaseHolder { get; }

    public string LeaseTakeoverCount { get; }

    public FencedRowColumns LeaseColumns { get; }

    public FencedRowKey<Guid> LeaseKey { get; }

    public IReadOnlyList<SqlKeyColumn> IdKeyColumns { get; }

    public IReadOnlyList<SqlKeyColumn> NaturalKeyColumns { get; }

    public IReadOnlyList<string> AllSelectColumns { get; }

    public FencedRowTable<Guid> CreateLeaseTable(ISqlDialect dialect, int commandTimeoutSeconds) =>
        FencedRowTable<Guid>.Create(
            dialect,
            Schema,
            TableName,
            LeaseKey,
            LeaseColumns,
            SequenceName,
            commandTimeoutSeconds: commandTimeoutSeconds
        );

    public static string LeaseStateLiteral(RowLeaseState state) =>
        ((short)state).ToString(CultureInfo.InvariantCulture);

    public static string SendStatusLiteral(NotificationSendStatus status) =>
        ((short)status).ToString(CultureInfo.InvariantCulture);
}
