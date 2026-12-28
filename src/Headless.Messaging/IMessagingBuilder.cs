// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Provides a fluent API for configuring messaging infrastructure.
/// </summary>
/// <remarks>
/// <para>
/// The messaging builder configures infrastructure and global behavior. Consumers declare themselves with
/// <see cref="BusConsumerAttribute"/> or <see cref="QueueConsumerAttribute"/> and register through their assembly's
/// generated <see cref="IMessagingModule"/>.
/// </para>
/// </remarks>
public interface IMessagingBuilder
{
    /// <summary>
    /// Configures how the response type of a request is named when no topic or message contract names it.
    /// </summary>
    /// <param name="configure">A delegate to configure the messaging conventions.</param>
    /// <returns>The current <see cref="IMessagingBuilder"/> instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="configure"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// Published, enqueued, and consumed messages take their name from their topic, never from a convention. Both sides of
    /// a request must name its response the same way, so use the same conventions in both services.
    /// </para>
    /// <para>
    /// <strong>Example:</strong>
    /// <code>
    /// options.UseConventions(c =>
    /// {
    ///     c.UseKebabCaseMessageNames(); // OrderQuote → order-quote
    ///     c.WithMessageNameSuffix(".v1"); // → order-quote.v1
    /// });
    /// </code>
    /// </para>
    /// </remarks>
    IMessagingBuilder UseConventions(Action<MessagingConventions> configure);
}
