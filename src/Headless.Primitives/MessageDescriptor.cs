// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Describes a message with a machine-readable <paramref name="Code"/> and a human-readable
/// <paramref name="Description"/>.
/// </summary>
/// <param name="Code">A distinct code identifying the message.</param>
/// <param name="Description">A human-readable description of the message.</param>
[PublicAPI]
public sealed record MessageDescriptor(string Code, [LocalizationRequired] string Description);
