// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Idempotency;

/// <summary>
/// Shared tag limits and validation used by both <c>Headless.Idempotency</c> and
/// <c>Headless.Idempotency.ResponseReplay</c> so tag rules cannot drift between packages.
/// </summary>
internal static class IdempotencyTagValidation
{
    internal const int TagMaxLength = 256;

    internal const int MaxTagsPerCall = 64;

    internal static void ValidateTag(string tag, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(tag, paramName: paramName);
        Argument.HasMaxLength(tag, TagMaxLength, paramName: paramName);
        Argument.IsPortableKey(tag, paramName: paramName);
    }
}
