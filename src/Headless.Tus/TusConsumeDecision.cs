// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>Creates the decision a consume callback returns: its value, and whether the upload is removed or kept.</summary>
[PublicAPI]
public static class TusConsumeDecision
{
    /// <summary>Removes the staged upload and gives <paramref name="value"/> to the caller.</summary>
    /// <param name="value">The callback's value. It may be <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static TusConsumeDecision<T> Remove<T>(T value)
    {
        return new TusConsumeDecision<T>(value, keepsUpload: false);
    }

    /// <summary>
    /// Keeps the staged upload for a later attempt, under the retention deadline it had, and gives
    /// <paramref name="value"/> to the caller.
    /// </summary>
    /// <param name="value">The callback's value. It may be <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static TusConsumeDecision<T> Keep<T>(T value)
    {
        return new TusConsumeDecision<T>(value, keepsUpload: true);
    }
}

/// <summary>
/// A consume callback's value with its choice to remove or keep the upload. Create one with
/// <see cref="TusConsumeDecision.Remove{T}"/> or <see cref="TusConsumeDecision.Keep{T}"/>.
/// </summary>
/// <typeparam name="T">The type of the callback's value.</typeparam>
[PublicAPI]
public sealed class TusConsumeDecision<T>
{
    internal TusConsumeDecision(T value, bool keepsUpload)
    {
        Value = value;
        KeepsUpload = keepsUpload;
    }

    /// <summary>The callback's value.</summary>
    public T Value { get; }

    /// <summary>Whether the upload stays in the store. <see langword="false"/> removes it.</summary>
    public bool KeepsUpload { get; }
}
