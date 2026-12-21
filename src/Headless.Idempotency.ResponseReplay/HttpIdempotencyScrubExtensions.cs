// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Idempotency;

/// <summary>
/// Helpers over <see cref="IIdempotentOperations" /> and <see cref="UnitOfWorkIdempotency" /> that replace settled
/// HTTP response-replay payloads with a caller-supplied <see cref="HttpIdempotencyReplacementResponse" /> encoded in
/// the package's own response frame, touching only response-replay records (<c>headless.idempotency.response/v2</c>)
/// and leaving non-HTTP idempotency records intact.
/// </summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class HttpIdempotencyScrubExtensions
{
    extension(IIdempotentOperations operations)
    {
        /// <summary>
        /// Replaces the stored HTTP response of the settled response-replay record for <paramref name="key" /> in the
        /// current tenant, keeping its admission row, fingerprint, lease state, generation, and retention intact.
        /// </summary>
        /// <param name="key">The durable store key (for example <see cref="IHttpIdempotencyContext.Key" />).</param>
        /// <param name="response">The replacement HTTP response to replay on future retries.</param>
        /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
        /// <returns><see langword="true" /> when a settled response-replay record matched and was replaced; otherwise <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="operations" /> or <paramref name="response" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The key, response headers, or current tenant id is invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The response status code is outside 100–599.</exception>
        public ValueTask<bool> ReplaceHttpResponseAsync(
            string key,
            HttpIdempotencyReplacementResponse response,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(response);

            var encoded = response.Encode();

            return operations.ReplaceResultAsync(
                key,
                encoded.Payload,
                encoded.Contract,
                expectedContract: encoded.Contract,
                cancellationToken
            );
        }

        /// <summary>
        /// Replaces the stored HTTP response of every settled response-replay record in the current tenant associated
        /// with <paramref name="tag" />, keeping each record's admission row, fingerprint, lease state, generation,
        /// and retention intact.
        /// </summary>
        /// <remarks>
        /// Only settled records stored under the HTTP response-replay contract are modified; non-HTTP idempotency
        /// records sharing the tag, non-matching records in the same tenant, and records in other tenants are left
        /// untouched. Prefer <c>unit.Idempotency.ReplaceHttpResponsesByTagAsync</c> inside an erasure unit of work so
        /// data erasure and response scrubbing commit atomically.
        /// </remarks>
        /// <param name="tag">The tag to match (for example a subject identifier).</param>
        /// <param name="response">The replacement HTTP response to replay on future retries.</param>
        /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
        /// <returns>The number of settled response-replay records whose payload was replaced.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="operations" /> or <paramref name="response" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The tag, response headers, or current tenant id is invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The response status code is outside 100–599.</exception>
        public ValueTask<int> ReplaceHttpResponsesByTagAsync(
            string tag,
            HttpIdempotencyReplacementResponse response,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(response);

            var encoded = response.Encode();

            return operations.ReplaceResultsByTagAsync(
                tag,
                encoded.Payload,
                encoded.Contract,
                expectedContract: encoded.Contract,
                cancellationToken
            );
        }
    }

    extension(UnitOfWorkIdempotency idempotency)
    {
        /// <summary>
        /// Replaces the stored HTTP response of the settled response-replay record for <paramref name="key" /> in the
        /// current tenant inside the bound unit's transaction, keeping its admission row, fingerprint, lease state,
        /// generation, and retention intact.
        /// </summary>
        /// <param name="key">The durable store key (for example <see cref="IHttpIdempotencyContext.Key" />).</param>
        /// <param name="response">The replacement HTTP response to replay on future retries.</param>
        /// <param name="cancellationToken">Token used to cancel the store commands.</param>
        /// <returns><see langword="true" /> when a settled response-replay record matched and was replaced; otherwise <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="idempotency" /> or <paramref name="response" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The key, response headers, or current tenant id is invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The response status code is outside 100–599.</exception>
        /// <exception cref="InvalidOperationException">The bound unit is no longer active or cannot host the write.</exception>
        public ValueTask<bool> ReplaceHttpResponseAsync(
            string key,
            HttpIdempotencyReplacementResponse response,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(response);

            var encoded = response.Encode();

            return idempotency.ReplaceResultAsync(
                key,
                encoded.Payload,
                encoded.Contract,
                expectedContract: encoded.Contract,
                cancellationToken
            );
        }

        /// <summary>
        /// Replaces the stored HTTP response of every settled response-replay record in the current tenant associated
        /// with <paramref name="tag" /> inside the bound unit's transaction, so subject erasure and response scrubbing
        /// commit or roll back atomically.
        /// </summary>
        /// <param name="tag">The tag to match (for example a subject identifier).</param>
        /// <param name="response">The replacement HTTP response to replay on future retries.</param>
        /// <param name="cancellationToken">Token used to cancel the store commands.</param>
        /// <returns>The number of settled response-replay records whose payload was replaced.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="idempotency" /> or <paramref name="response" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The tag, response headers, or current tenant id is invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The response status code is outside 100–599.</exception>
        /// <exception cref="InvalidOperationException">The bound unit is no longer active or cannot host the write.</exception>
        public ValueTask<int> ReplaceHttpResponsesByTagAsync(
            string tag,
            HttpIdempotencyReplacementResponse response,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(response);

            var encoded = response.Encode();

            return idempotency.ReplaceResultsByTagAsync(
                tag,
                encoded.Payload,
                encoded.Contract,
                expectedContract: encoded.Contract,
                cancellationToken
            );
        }
    }
}
