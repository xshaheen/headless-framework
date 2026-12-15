// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// Refuses requests to the decorated controller or action that carry no idempotency key with <c>400</c>
/// (<see cref="HttpIdempotencyErrors.Codes.IdempotencyKeyRequired" />), so a client cannot run the operation without duplicate
/// protection. Minimal API endpoints and route groups apply the same behavior with <c>RequireIdempotencyKey()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Only requests whose HTTP method is in <see cref="HttpIdempotencyOptions.Methods" /> and for which
/// <see cref="HttpIdempotencyOptions.ShouldApply" /> allows idempotency are refused when the key header is absent.
/// <see cref="DisableResponseReplayAttribute" /> still takes precedence over this attribute on the same endpoint.
/// </para>
/// <para>
/// <c>AddHeadlessHttpIdempotency(...)</c> automatically attaches OpenAPI <see cref="Headless.Api.HttpContractMetadata" />
/// for decorated MVC actions whose HTTP method is in <see cref="HttpIdempotencyOptions.Methods" />.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class RequireIdempotencyKeyAttribute : Attribute;
