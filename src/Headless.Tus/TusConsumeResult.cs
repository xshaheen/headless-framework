// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// What a consume call did with the upload, and the value its callback returned. <see langword="default"/> is
/// <see cref="Unavailable"/>.
/// </summary>
/// <typeparam name="T">The type of the callback's value.</typeparam>
[PublicAPI]
#pragma warning disable CA1815 // A result envelope, not a comparable key: equality would compare the callback's values.
public readonly struct TusConsumeResult<T>
#pragma warning restore CA1815
{
    private TusConsumeResult(TusConsumeOutcome outcome, T value)
    {
        Outcome = outcome;
        Value = value;
    }

    /// <summary>What happened to the upload.</summary>
    public TusConsumeOutcome Outcome { get; }

    /// <summary>The callback's value, which may be <see langword="null"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Outcome"/> is <see cref="TusConsumeOutcome.Unavailable"/>, so no callback returned a value.
    /// </exception>
    public T Value
    {
        get =>
            Outcome is TusConsumeOutcome.Unavailable
                ? throw new InvalidOperationException(
                    "The upload was unavailable, so there is no value. Check the outcome before reading the value."
                )
                : field;
    }

#pragma warning disable CA1000 // The factories live on the result type, as on its siblings, so an implementation or a fake of ITusUploads creates one directly.
    /// <summary>The result of a call whose callback never ran.</summary>
    public static TusConsumeResult<T> Unavailable => default;

    /// <summary>The result of a call whose callback chose to remove the upload.</summary>
    /// <param name="value">The callback's value.</param>
    /// <returns>The result.</returns>
    public static TusConsumeResult<T> Removed(T value)
    {
        return new TusConsumeResult<T>(TusConsumeOutcome.Removed, value);
    }

    /// <summary>The result of a call whose callback chose to keep the upload.</summary>
    /// <param name="value">The callback's value.</param>
    /// <returns>The result.</returns>
    public static TusConsumeResult<T> Kept(T value)
    {
        return new TusConsumeResult<T>(TusConsumeOutcome.Kept, value);
    }
#pragma warning restore CA1000
}
