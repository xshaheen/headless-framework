// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Idempotency.Resources;

internal static class IdempotencyMessageDescriber
{
    public static ErrorDescriptor KeyReused()
    {
        return new(
            code: HttpIdempotencyErrorCodes.KeyReused,
            description: IdempotencyMessagesText.IdempotencyKeyReused()
        );
    }

    public static ErrorDescriptor InFlight()
    {
        return new(
            code: HttpIdempotencyErrorCodes.InFlight,
            description: IdempotencyMessagesText.IdempotencyInFlight()
        );
    }

    public static ErrorDescriptor InFlightTimeout()
    {
        return new(
            code: HttpIdempotencyErrorCodes.InFlightTimeout,
            description: IdempotencyMessagesText.IdempotencyInFlightTimeout()
        );
    }

    public static ErrorDescriptor KeyRequired()
    {
        return new(
            code: HttpIdempotencyErrorCodes.KeyRequired,
            description: IdempotencyMessagesText.IdempotencyKeyRequired()
        );
    }

    public static ErrorDescriptor BodyTooLarge()
    {
        return new(
            code: HttpIdempotencyErrorCodes.BodyTooLarge,
            description: IdempotencyMessagesText.IdempotencyBodyTooLarge()
        );
    }

    public static ErrorDescriptor ResponseTooLarge()
    {
        return new(
            code: HttpIdempotencyErrorCodes.ResponseTooLarge,
            description: IdempotencyMessagesText.IdempotencyResponseTooLarge()
        );
    }

    public static ErrorDescriptor KeyMalformed()
    {
        return new(
            code: HttpIdempotencyErrorCodes.KeyMalformed,
            description: IdempotencyMessagesText.IdempotencyKeyMalformed()
        );
    }
}
