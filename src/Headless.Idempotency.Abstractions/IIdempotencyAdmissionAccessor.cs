// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// Reads the <see cref="IdempotentAdmission" /> the current execution context is running under, if any.
/// </summary>
/// <remarks>
/// Application handlers inject this abstraction instead of reading <c>HttpContext</c> directly so they can fence
/// writes (<c>unit.Idempotency.FenceAsync(admission)</c>) and record recovery points without taking an ASP.NET Core
/// dependency. HTTP hosts register an <c>HttpContext</c>-backed implementation through
/// <c>AddHeadlessHttpIdempotency(...)</c>.
/// </remarks>
[PublicAPI]
public interface IIdempotencyAdmissionAccessor
{
    /// <summary>
    /// Gets the active admission, or <see langword="null" /> when the current execution was not admitted under an
    /// idempotency key.
    /// </summary>
    IdempotentAdmission? Admission { get; }
}
