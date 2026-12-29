// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.UnitOfWork;

namespace Headless.Messaging.Testing.Internal;

/// <summary>Headers the recording transports stamp on outgoing messages for the recording consume pipeline.</summary>
internal static class RecordingHeaders
{
    /// <summary>
    /// The <see cref="MessageObservationStore.Generation"/> at send time. A message consumed under a later generation
    /// was sent before a reset cleared the round it belongs to; its Published record is gone and its observations
    /// belong to no current test.
    /// </summary>
    public const string ResetGeneration = "headless-testing-reset-generation";

    /// <summary>Whether the message was sent in a round that a reset has cleared since.</summary>
    public static bool IsFromClearedRound(IDictionary<string, string?> headers, long currentGeneration)
    {
        return headers.TryGetValue(ResetGeneration, out var stamped)
            && long.TryParse(stamped, NumberStyles.None, CultureInfo.InvariantCulture, out var sentGeneration)
            && sentGeneration != currentGeneration;
    }

    /// <summary>
    /// Whether the consumer runs on the unit of a rehearsal, which is rolled back before the consumer runs again.
    /// </summary>
    public static bool IsRehearsal(IUnitOfWork? unitOfWork)
    {
        return unitOfWork is UnitOfWorkHandle { IsRehearsal: true };
    }
}
