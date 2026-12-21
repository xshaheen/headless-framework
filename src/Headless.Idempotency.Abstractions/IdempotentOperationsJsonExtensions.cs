// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Headless.Checks;

namespace Headless.Idempotency;

/// <summary>
/// Typed JSON helpers over the byte-oriented idempotency API. They take source-generated
/// <see cref="JsonTypeInfo{T}" /> metadata rather than reflection options, so they work under trimming and native AOT.
/// </summary>
[PublicAPI]
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "C# 14 extension member blocks emit compiler-generated marker members differing only by case."
)]
public static class IdempotentOperationsJsonExtensions
{
    extension(IIdempotentOperations operations)
    {
        /// <summary>Serializes <paramref name="result" /> as UTF-8 JSON and completes the admitted operation with it.</summary>
        /// <typeparam name="T">The result type.</typeparam>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="result">The result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the JSON is written under.</param>
        /// <param name="retention">How long the result replays; the admission's retention when <see langword="null" />.</param>
        /// <param name="cancellationToken">Token used to cancel the database calls before the commit.</param>
        /// <returns>A task that completes when the result is committed.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was stored.</exception>
        public ValueTask CompleteAsync<T>(
            IdempotentAdmission admission,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            TimeSpan? retention = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return operations.CompleteAsync(admission, payload, contract, retention, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="state" /> as UTF-8 JSON and records it with <paramref name="point" /> as the
        /// admitted operation's last finished step.
        /// </summary>
        /// <typeparam name="T">The state type.</typeparam>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="point">The finished step's name.</param>
        /// <param name="state">The state the step left behind.</param>
        /// <param name="typeInfo">The state type's JSON metadata.</param>
        /// <param name="contract">The contract tag the JSON is written under.</param>
        /// <param name="cancellationToken">Token used to cancel the database calls before the commit.</param>
        /// <returns>A task that completes when the recovery point is committed.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The point name, the serialized state, or the contract is invalid or too long.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was stored.</exception>
        public ValueTask SetRecoveryPointAsync<T>(
            IdempotentAdmission admission,
            string point,
            T state,
            JsonTypeInfo<T> typeInfo,
            string contract,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(state, typeInfo);

            return operations.SetRecoveryPointAsync(admission, point, payload, contract, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="result" /> as UTF-8 JSON and replaces the stored result of the settled record
        /// for <paramref name="key" /> in the current tenant.
        /// </summary>
        /// <typeparam name="T">The replacement result type.</typeparam>
        /// <param name="key">The idempotency key.</param>
        /// <param name="result">The replacement result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the replacement JSON is written under.</param>
        /// <param name="expectedContract">
        /// When specified, replaces the record only if its stored result uses this contract; <see langword="null" />
        /// matches any contract.
        /// </param>
        /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
        /// <returns><see langword="true" /> when a settled record matched and was replaced; otherwise <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        public ValueTask<bool> ReplaceResultAsync<T>(
            string key,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return operations.ReplaceResultAsync(key, payload, contract, expectedContract, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="result" /> as UTF-8 JSON and replaces the stored result of every settled record
        /// in the current tenant associated with <paramref name="tag" />.
        /// </summary>
        /// <typeparam name="T">The replacement result type.</typeparam>
        /// <param name="tag">The tag to match.</param>
        /// <param name="result">The replacement result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the replacement JSON is written under.</param>
        /// <param name="expectedContract">
        /// When specified, replaces only settled records whose stored result uses this contract;
        /// <see langword="null" /> matches any contract.
        /// </param>
        /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
        /// <returns>The number of settled records whose result was replaced.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        public ValueTask<int> ReplaceResultsByTagAsync<T>(
            string tag,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(operations);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return operations.ReplaceResultsByTagAsync(tag, payload, contract, expectedContract, cancellationToken);
        }
    }

    extension(UnitOfWorkIdempotency idempotency)
    {
        /// <summary>
        /// Serializes <paramref name="result" /> as UTF-8 JSON and completes the admitted operation with it inside the
        /// bound unit's transaction.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="result">The result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the JSON is written under.</param>
        /// <param name="retention">How long the result replays; the admission's retention when <see langword="null" />.</param>
        /// <param name="cancellationToken">Token used to cancel the database commands.</param>
        /// <returns>A task that completes when the result is written.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was written.</exception>
        public ValueTask CompleteAsync<T>(
            IdempotentAdmission admission,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            TimeSpan? retention = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return idempotency.CompleteAsync(admission, payload, contract, retention, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="state" /> as UTF-8 JSON and records it with <paramref name="point" /> as the
        /// admitted operation's last finished step inside the bound unit's transaction.
        /// </summary>
        /// <typeparam name="T">The state type.</typeparam>
        /// <param name="admission">The admitted operation.</param>
        /// <param name="point">The finished step's name.</param>
        /// <param name="state">The state the step left behind.</param>
        /// <param name="typeInfo">The state type's JSON metadata.</param>
        /// <param name="contract">The contract tag the JSON is written under.</param>
        /// <param name="cancellationToken">Token used to cancel the database commands.</param>
        /// <returns>A task that completes when the recovery point is written.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">The point name, the serialized state, or the contract is invalid or too long.</exception>
        /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was written.</exception>
        public ValueTask SetRecoveryPointAsync<T>(
            IdempotentAdmission admission,
            string point,
            T state,
            JsonTypeInfo<T> typeInfo,
            string contract,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(state, typeInfo);

            return idempotency.SetRecoveryPointAsync(admission, point, payload, contract, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="result" /> as UTF-8 JSON and replaces the stored result of the settled record
        /// for <paramref name="key" /> in the current tenant inside the bound unit's transaction.
        /// </summary>
        /// <typeparam name="T">The replacement result type.</typeparam>
        /// <param name="key">The idempotency key.</param>
        /// <param name="result">The replacement result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the replacement JSON is written under.</param>
        /// <param name="expectedContract">
        /// When specified, replaces the record only if its stored result uses this contract; <see langword="null" />
        /// matches any contract.
        /// </param>
        /// <param name="cancellationToken">Token used to cancel the store commands.</param>
        /// <returns><see langword="true" /> when a settled record matched and was replaced; otherwise <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        public ValueTask<bool> ReplaceResultAsync<T>(
            string key,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return idempotency.ReplaceResultAsync(key, payload, contract, expectedContract, cancellationToken);
        }

        /// <summary>
        /// Serializes <paramref name="result" /> as UTF-8 JSON and replaces the stored result of every settled record
        /// in the current tenant associated with <paramref name="tag" /> inside the bound unit's transaction.
        /// </summary>
        /// <typeparam name="T">The replacement result type.</typeparam>
        /// <param name="tag">The tag to match.</param>
        /// <param name="result">The replacement result.</param>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <param name="contract">The contract tag the replacement JSON is written under.</param>
        /// <param name="expectedContract">
        /// When specified, replaces only settled records whose stored result uses this contract;
        /// <see langword="null" /> matches any contract.
        /// </param>
        /// <param name="cancellationToken">Token used to cancel the store commands.</param>
        /// <returns>The number of settled records whose result was replaced.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        public ValueTask<int> ReplaceResultsByTagAsync<T>(
            string tag,
            T result,
            JsonTypeInfo<T> typeInfo,
            string contract,
            string? expectedContract = null,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(idempotency);
            Argument.IsNotNull(typeInfo);

            var payload = JsonSerializer.SerializeToUtf8Bytes(result, typeInfo);

            return idempotency.ReplaceResultsByTagAsync(tag, payload, contract, expectedContract, cancellationToken);
        }
    }

    extension(IdempotentResult result)
    {
        /// <summary>Deserializes the stored UTF-8 JSON result.</summary>
        /// <typeparam name="T">The result type.</typeparam>
        /// <param name="typeInfo">The result type's JSON metadata.</param>
        /// <returns>The result.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="JsonException">The stored bytes are not valid JSON for <typeparamref name="T" />.</exception>
        public T? Deserialize<T>(JsonTypeInfo<T> typeInfo)
        {
            Argument.IsNotNull(result);
            Argument.IsNotNull(typeInfo);

            return JsonSerializer.Deserialize(result.Payload.Span, typeInfo);
        }
    }

    extension(IdempotentRecoveryPoint recoveryPoint)
    {
        /// <summary>Deserializes the recovery point's UTF-8 JSON state.</summary>
        /// <typeparam name="T">The state type.</typeparam>
        /// <param name="typeInfo">The state type's JSON metadata.</param>
        /// <returns>The state.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="JsonException">The stored bytes are not valid JSON for <typeparamref name="T" />.</exception>
        public T? Deserialize<T>(JsonTypeInfo<T> typeInfo)
        {
            Argument.IsNotNull(recoveryPoint);
            Argument.IsNotNull(typeInfo);

            return JsonSerializer.Deserialize(recoveryPoint.State.Span, typeInfo);
        }
    }
}
