// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace AwesomeAssertions.Specialized;

/// <summary>AwesomeAssertions extension methods for asserting the <see cref="Error"/> an async delegate throws.</summary>
[PublicAPI]
public static class AsyncFunctionAssertionsExtensions
{
    /// <summary>
    /// Asserts that the async action throws exactly <paramref name="error"/>, for example
    /// <c>await act.Should().ThrowErrorAsync(Error.NotFound("Order", id))</c>.
    /// </summary>
    /// <remarks>
    /// Errors compare by value: the kind, the codes, and the messages, but not a descriptor's params. Any exception that
    /// carries an error counts, so the assertion holds for <c>throw Error.X(...)</c>, for a type derived from
    /// <see cref="ErrorException"/>, and for another <see cref="IHasError"/> exception.
    /// </remarks>
    /// <param name="action">The async assertion subject.</param>
    /// <param name="error">The expected error.</param>
    /// <param name="because">Reason text forwarded to the assertion failure message.</param>
    /// <param name="becauseArgs">Arguments for the <paramref name="because"/> format string.</param>
    /// <returns>Assertion object for further chaining.</returns>
    public static async Task<ExceptionAssertions<Exception>> ThrowErrorAsync<TTask, TAssertions>(
        this AsyncFunctionAssertions<TTask, TAssertions> action,
        Error error,
        string because = "",
        params object[] becauseArgs
    )
        where TTask : Task
        where TAssertions : AsyncFunctionAssertions<TTask, TAssertions>
    {
        var assertions = await action.ThrowAsync<Exception>(because, becauseArgs).ConfigureAwait(false);

        assertions
            .Which.Should()
            .BeAssignableTo<IHasError>(because, becauseArgs)
            .Which.Error.Should()
            .Be(error, because, becauseArgs);

        return assertions;
    }
}
