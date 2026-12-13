// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.OpenApi;

/// <summary>
/// The names of the <c>x-headless-*</c> vendor extensions that tell a client generator what each operation needs and can
/// answer. Their shapes are a public contract: the domain guide documents each one.
/// </summary>
internal static class ClientSemanticExtensions
{
    /// <summary>Operation: <c>{ "header": string, "required": bool }</c> on an operation that takes an idempotency key.</summary>
    public const string Idempotency = "x-headless-idempotency";

    /// <summary>
    /// Operation: <c>[{ "status": int, "code": string }]</c>, the error codes the operation can answer, ordered by status
    /// then code.
    /// </summary>
    public const string ProblemCodes = "x-headless-problem-codes";

    /// <summary>Operation: the <c>operationId</c> of the read that returns the entity tag an <c>If-Match</c> write needs.</summary>
    public const string EntityTagSource = "x-headless-entity-tag-source";

    /// <summary>Document: <c>[{ "name": string, "purpose": string }]</c>, the request headers the client sets on every call.</summary>
    public const string ManagedHeaders = "x-headless-managed-headers";

    /// <summary>
    /// Document: <c>[{ "code": string, "constants": [{ "package", "type", "name" }] }]</c>,
    /// every error code the application can answer, ordered by code, one entry per <see cref="Headless.Api.WireErrorCode"/>.
    /// </summary>
    public const string ErrorCodes = "x-headless-error-codes";

    /// <summary>
    /// Document: <c>[{ "code": string, "constants": [{ "package", "type", "name" }] }]</c>,
    /// every generated message code the application declares, ordered by code, one entry per
    /// <see cref="Headless.Api.WireMessageCode"/>. Omitted when no message catalogs are registered.
    /// </summary>
    public const string MessageCodes = "x-headless-message-codes";

    /// <summary>Document: <c>[{ "name": string, "package": string, "constant": string }]</c>, the header names, by name.</summary>
    public const string Headers = "x-headless-headers";
}
