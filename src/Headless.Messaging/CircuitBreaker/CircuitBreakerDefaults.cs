// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Sockets;
using Headless.Primitives;
using Headless.UnitOfWork;

namespace Headless.Messaging;

/// <summary>
/// Provides default predicates and constants for circuit breaker behavior.
/// </summary>
public static class CircuitBreakerDefaults
{
    /// <summary>
    /// Determines whether an exception is transient and should count toward the circuit breaker failure threshold.
    /// </summary>
    /// <remarks>
    /// Transient exceptions indicate infrastructure or connectivity problems with the dependency (broker, network, etc.)
    /// and are appropriate signals to open the circuit. Non-transient exceptions such as deserialization errors or
    /// message validation failures indicate problems with the message itself and should not trip the circuit breaker,
    /// since the dependency is likely healthy.
    /// <para>
    /// An <see cref="UnavailableError"/> that a consumer returns or throws counts. A <see cref="RateLimitedError"/> does
    /// not, because the dependency is up and answered.
    /// </para>
    /// </remarks>
    /// <param name="exception">The exception to classify.</param>
    /// <returns>
    /// <see langword="true"/> if the exception is transient and should contribute to circuit breaker trips;
    /// <see langword="false"/> if the exception is permanent and the circuit breaker should ignore it.
    /// </returns>
    public static bool IsTransient(Exception exception)
    {
        return exception switch
        {
            TimeoutException => true,
            HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError } => true,
            HttpRequestException { InnerException: SocketException } => true,
            SocketException => true,
            BrokerConnectionException => true,
            // A database that is unreachable, overloaded, or failing over, such as the message store during an outage.
            // SqlClient reports none of these through DbException.IsTransient, so the shared relational classifier
            // also reads SQL Server error numbers and PostgreSQL SQLSTATEs.
            _ when RelationalTransientFaults.IsTransient(exception, CancellationToken.None) => true,
            // The handler's own word that its dependency is down: an UnavailableError it returned or threw, or one from a
            // command that joined its unit of work and that it left unhandled. A RateLimitedError stays out, because the
            // dependency answered and the retry already waits as long as it asked.
            IHasError { Error: UnavailableError } => true,
            TaskCanceledException tce when !tce.CancellationToken.IsCancellationRequested => true,
            _ => false,
        };
    }
}
