// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Emails;

/// <summary>
/// Describes a batch of distinct email messages sent through <see cref="IBatchEmailSender"/>.
/// </summary>
[PublicAPI]
public sealed record SendBatchEmailRequest
{
    /// <summary>Gets the email messages to send in this batch. Must contain at least one message.</summary>
    public required IReadOnlyList<SendSingleEmailRequest> Emails { get; init; }

    /// <summary>
    /// Gets an optional batch-level idempotency key. Providers with native batch deduplication (such as Resend,
    /// via the <c>Idempotency-Key</c> header) forward it; other providers ignore it.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Gets the server-side batch validation strategy for providers that distinguish permissive partial success
    /// from strict all-or-nothing validation (such as Resend's <c>x-batch-validation</c> header). Defaults to
    /// <see cref="EmailBatchValidationMode.Permissive"/>.
    /// </summary>
    public EmailBatchValidationMode ValidationMode { get; init; } = EmailBatchValidationMode.Permissive;

    /// <summary>
    /// Validates batch-level invariants (<see cref="Emails"/> non-empty, defined <see cref="ValidationMode"/>,
    /// and valid optional <see cref="IdempotencyKey"/>) without validating individual email entries.
    /// </summary>
    public void ValidateEnvelope()
    {
        _ValidateEnvelope(this);
    }

    /// <summary>
    /// Validates batch-level invariants and every contained <see cref="SendSingleEmailRequest"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException">
    /// <see cref="Emails"/> or any element in <see cref="Emails"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="Emails"/> is empty, <see cref="ValidationMode"/> is undefined, or an idempotency key, header, tag,
    /// or attachment <c>ContentId</c> is invalid.
    /// </exception>
    /// <exception cref="InvalidOperationException">An email in <see cref="Emails"/> has no HTML or text body.</exception>
    public void Validate()
    {
        _Validate(this);
    }

    private static void _ValidateEnvelope(SendBatchEmailRequest request)
    {
        if (request.Emails is null)
        {
            throw new ArgumentNullException(nameof(request), "Batch Emails collection must not be null.");
        }

        if (request.Emails.Count == 0)
        {
            throw new ArgumentException("Batch Emails collection must contain at least one email.", nameof(request));
        }

        if (!Enum.IsDefined(request.ValidationMode))
        {
            throw new ArgumentException($"Unknown batch validation mode '{request.ValidationMode}'.", nameof(request));
        }

        if (request.IdempotencyKey is not null)
        {
            SendSingleEmailRequest.ValidateIdempotencyKey(request.IdempotencyKey);
        }
    }

    private static void _Validate(SendBatchEmailRequest request)
    {
        _ValidateEnvelope(request);

        for (var i = 0; i < request.Emails.Count; i++)
        {
            var email = request.Emails[i]
                ?? throw new ArgumentNullException(nameof(request), "Batch Emails must not contain null entries.");

            email.Validate();
        }
    }
}

/// <summary>
/// Controls how a batch-capable email provider handles per-item validation failures within a batch.
/// </summary>
[PublicAPI]
public enum EmailBatchValidationMode
{
    /// <summary>
    /// Allows partial success: valid emails in the batch are sent while invalid items return per-item failures.
    /// </summary>
    Permissive = 0,

    /// <summary>
    /// All-or-nothing validation: if any email in the batch fails server-side validation, the entire batch fails.
    /// </summary>
    Strict = 1,
}
