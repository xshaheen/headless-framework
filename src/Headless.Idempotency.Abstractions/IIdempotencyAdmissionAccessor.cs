// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// Reads and scopes the ambient <see cref="IdempotentAdmission" /> the current execution context is running under.
/// </summary>
/// <remarks>
/// Application handlers inject this abstraction instead of reading <c>HttpContext</c> directly so they can fence
/// writes (<c>unit.Idempotency.FenceAsync(admission)</c>) and record recovery points without taking an ASP.NET Core
/// dependency. Both <c>AddHeadlessIdempotency(...)</c> and <c>AddHeadlessHttpIdempotency(...)</c> register
/// <see cref="AsyncLocalIdempotencyAdmissionAccessor.Instance" /> by default; HTTP middleware, messaging consumers,
/// background jobs, and tests establish an admission for a scope through <see cref="Change" />.
/// </remarks>
[PublicAPI]
public interface IIdempotencyAdmissionAccessor
{
    /// <summary>
    /// Gets the active admission, or <see langword="null" /> when the current execution was not admitted under an
    /// idempotency key.
    /// </summary>
    IdempotentAdmission? Admission { get; }

    /// <summary>
    /// Sets the ambient admission to <paramref name="admission" /> for the current async execution flow and returns a
    /// handle that restores the previous admission when disposed.
    /// </summary>
    /// <param name="admission">
    /// The admission to make active, or <see langword="null" /> to clear the ambient admission for the scope.
    /// </param>
    /// <returns>
    /// A disposable handle that ends the scope, so the enclosing scope's admission is current again. Disposing it also
    /// ends the scope in every task the scope started.
    /// </returns>
    [MustDisposeResource]
    IDisposable Change(IdempotentAdmission? admission);
}
