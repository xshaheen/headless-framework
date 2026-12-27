// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Dashboard;

/// <summary>
/// The <c>HeadlessDashboardForwarding</c> scheme: admits a call another Messaging node forwarded, by its signature
/// under the shared key or by the host's forwarding policy, and only then reads the operator and the access the serving
/// node sent.
/// </summary>
/// <remarks>
/// <para>
/// A request without the hop, signature, or old key header gets no result, so a browser's own session still decides
/// for it. In key mode a forwarded call fails (<c>401</c>, refusal <c>key-rejected</c>) when its signature is missing,
/// malformed, outside <see cref="DashboardForwardingOptions.MaxClockSkew"/>, already used, or matches neither
/// <see cref="DashboardForwardingOptions.Key"/> nor <see cref="DashboardForwardingOptions.PreviousKey"/>, and when it
/// carries the raw key header older builds sent; a call whose signature matches but whose target node header does not
/// name this node fails (<c>401</c>, refusal <c>wrong-node</c>) without recording its nonce. Under a host policy, a
/// node the
/// policy's schemes do not authenticate fails too; a node they authenticate but the policy denies gets an identity
/// without the admitted claim, so the forwarding policy refuses it (<c>403</c>, refusal <c>policy-denied</c>). Neither
/// reaches a store.
/// </para>
/// <para>
/// The admitted identity names the operator <c>{actor} via {serving node}</c> (shortening only the node's part with
/// <c>…</c> to fit the 200-character ledger limit) and carries the lower of the serving node's decision and this node's
/// <see cref="DashboardForwardingOptions.ForwardedAccess"/>. A placeholder or missing actor gets no name, so the
/// forwarding policy refuses its writes.
/// </para>
/// </remarks>
internal sealed class ForwardingAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<HeadlessDashboardOptions> dashboard,
    TimeProvider time,
    ForwardingNonceCache nonces,
    PeerDirectory directory
) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    // Bounded so that the operator's own name stays whole inside the joined ledger name.
    private const int _MaxActorLength = 128;

    // Bounded to the shortest limit a module's ledger puts on an operator's name (200 characters), so forwarded writes
    // never fail validation after admission.
    private const int _MaxAdmittedNameLength = 200;
    private const string _ViaSeparator = " via ";

    // Matches NodeId.MaxLength so every valid node identifier the framework allows can forward calls.
    private const int _MaxHopLength = 256;

    // A single UTF-16 code unit escapes to at most 9 ASCII characters (%XX%XX%XX); capping raw length avoids unbounded
    // allocation before unescaping.
    private const int _MaxEscapedHopLength = _MaxHopLength * 9;

    // Matches the server's default MaxRequestBodySize: the body is buffered before its signature is checked, so a
    // server with no request body size limit still gets a fixed upper bound.
    private const long _DefaultMaxBodyBytes = 30_000_000;
    private const int _BodyReadBufferSize = 16 * 1024;

    private static readonly BadHttpRequestException _BodyTooLargeFailure = new(
        "The forwarded call's body exceeds the allowed size.",
        StatusCodes.Status413PayloadTooLarge
    );

    private static readonly AuthenticationFailureException _WrongNodeFailure = new(
        "The forwarded call was addressed to another node."
    );

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var forwarding = dashboard.Value.Forwarding;

        if (!forwarding.IsEnabled || !_IsModuleRequest())
        {
            return AuthenticateResult.NoResult();
        }

        var rawHop = Request.Headers[ForwardingProtocol.HopHeader].ToString();

        if (
            rawHop.Length == 0
            && !Request.Headers.ContainsKey(ForwardingProtocol.SignatureHeader)
            && !Request.Headers.ContainsKey(ForwardingProtocol.LegacyKeyHeader)
        )
        {
            return AuthenticateResult.NoResult();
        }

        var hop = _NodeName(rawHop);

        if (hop is null)
        {
            return AuthenticateResult.Fail("A forwarded call must name its serving node in the hop header.");
        }

        if (forwarding.Key is not null)
        {
            // Each reason is a fixed string: it reaches the host's authentication logs, so it never carries the key,
            // the signature, or the signed string. The signature covers the hop header as sent.
            var verification = await _VerifySignatureAsync(forwarding, rawHop).ConfigureAwait(false);

            if (verification.IsTooLarge)
            {
                return AuthenticateResult.Fail(_BodyTooLargeFailure);
            }

            if (verification.IsWrongNode)
            {
                return AuthenticateResult.Fail(_WrongNodeFailure);
            }

            if (verification.Refusal is { } refusal)
            {
                return AuthenticateResult.Fail(refusal);
            }
        }
        else
        {
            var admitted = await _EvaluateHostPolicyAsync(forwarding.Policy!).ConfigureAwait(false);

            if (admitted is null)
            {
                return AuthenticateResult.Fail("The calling node did not authenticate for the forwarding policy.");
            }

            if (admitted == false)
            {
                // Authenticated but denied: an identity without the admitted claim makes the forwarding policy forbid
                // the call, so the serving node tells "policy denied" from "not authenticated".
                var denied = new ClaimsIdentity([new Claim(ForwardingProtocol.FromClaim, hop)], Scheme.Name);
                return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(denied), Scheme.Name));
            }
        }

        return AuthenticateResult.Success(new AuthenticationTicket(_Admit(hop), Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);

        if (ReferenceEquals(result.Failure, _BodyTooLargeFailure))
        {
            // Do not set the refusal header: an oversized body is not a rejected key or policy denial.
            Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        if (ReferenceEquals(result.Failure, _WrongNodeFailure))
        {
            Response.Headers[ForwardingProtocol.RefusalHeader] = ForwardingProtocol.RefusalWrongNode;
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (result.Failure is not null)
        {
            Response.Headers[ForwardingProtocol.RefusalHeader] = dashboard.Value.Forwarding.Key is not null
                ? ForwardingProtocol.RefusalKey
                : ForwardingProtocol.RefusalPolicy;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);

        if (result.Succeeded)
        {
            Response.Headers[ForwardingProtocol.RefusalHeader] = result.Principal.HasClaim(static claim =>
                string.Equals(claim.Type, ForwardingProtocol.AdmittedClaim, StringComparison.Ordinal)
            )
                ? ForwardingProtocol.RefusalAccess
                : ForwardingProtocol.RefusalPolicy;
        }

        Response.StatusCode = StatusCodes.Status403Forbidden;
    }

    // Admitted when neither refusal nor too-large is set.
    private async Task<VerificationResult> _VerifySignatureAsync(DashboardForwardingOptions forwarding, string rawHop)
    {
        // A node on an older build sends its raw key to every peer; refusing the header makes that build fail loudly
        // during a rollout instead of leaving it half working.
        if (Request.Headers.ContainsKey(ForwardingProtocol.LegacyKeyHeader))
        {
            return VerificationResult.Refused(
                "The forwarded call sent a raw forwarding key; peers must sign their calls."
            );
        }

        if (
            !ForwardingSignature.TryParse(
                Request.Headers[ForwardingProtocol.SignatureHeader].ToString(),
                out var timestamp,
                out var nonce,
                out var signature
            )
        )
        {
            return VerificationResult.Refused("The forwarding signature is missing or malformed.");
        }

        // The signature carries whole Unix seconds, so round fractional skew up rather than truncating sub-second
        // values to zero.
        var skew = (long)Math.Ceiling(forwarding.MaxClockSkew.TotalSeconds);
        var now = time.GetUtcNow().ToUnixTimeSeconds();

        if (timestamp < now - skew || timestamp > now + skew)
        {
            return VerificationResult.Refused("The forwarding signature is outside the allowed clock skew.");
        }

        var body = await _BodyHashAsync().ConfigureAwait(false);

        if (body.IsTooLarge)
        {
            return VerificationResult.TooLarge;
        }

        if (body.Hash is null)
        {
            return VerificationResult.Refused("The forwarded call's body could not be read.");
        }

        var rawTo = Request.Headers[ForwardingProtocol.NodeHeader].ToString();
        var canonical = ForwardingSignature.Canonical(
            timestamp,
            nonce,
            Request.Method,
            _Target(),
            body.Hash,
            rawHop,
            rawTo,
            Request.Headers[ForwardingProtocol.ActorHeader].ToString(),
            Request.Headers[ForwardingProtocol.AccessHeader].ToString(),
            Request.Headers[ForwardingProtocol.PayloadHeader].ToString()
        );

        // Both keys are always checked, so the time taken does not say which one matched.
        var current = ForwardingSignature.Matches(signature, forwarding.Key!, canonical);
        var previous =
            forwarding.PreviousKey is not null
            && ForwardingSignature.Matches(signature, forwarding.PreviousKey, canonical);

        if (!current && !previous)
        {
            return VerificationResult.Refused("The forwarding signature does not match.");
        }

        // Checked after the signature matched and before the nonce is recorded: only a caller holding the key learns
        // the name mismatch, and a call meant for another node takes no nonce slot here.
        if (_NodeName(rawTo) is not { } targetNode || !directory.IsLocal(targetNode))
        {
            return VerificationResult.WrongNode;
        }

        // Recorded only after the signature matched and the node matched, so a caller without the key cannot fill the cache.
        return nonces.TryUse(nonce, timestamp + skew)
            ? VerificationResult.Admitted
            : VerificationResult.Refused("The forwarding signature was already used.");
    }

    // The hex SHA-256 of the body, read through a rewindable buffer so the endpoint still reads it. Uses the server's
    // request body size limit when one is set, or _DefaultMaxBodyBytes otherwise, and distinguishes an oversized body
    // from other read failures so the caller receives 413 rather than 401 key-rejected.
    private async Task<BodyHashResult> _BodyHashAsync()
    {
        var limit = Context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? _DefaultMaxBodyBytes;

        if (Request.ContentLength is { } contentLength && contentLength > limit)
        {
            return BodyHashResult.TooLarge;
        }

        // Allow buffering one byte past the limit so an over-limit read is detected directly rather than through a
        // generic FileBufferingReadStream IOException.
        var bufferLimit = limit < long.MaxValue ? limit + 1 : long.MaxValue;
        Request.EnableBuffering(bufferLimit: bufferLimit);

        var buffer = ArrayPool<byte>.Shared.Rent(_BodyReadBufferSize);

        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalBytes = 0;

            while (true)
            {
                var remaining = limit < long.MaxValue ? limit + 1 - totalBytes : buffer.Length;
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await Request
                    .Body.ReadAsync(buffer.AsMemory(0, toRead), Context.RequestAborted)
                    .ConfigureAwait(false);

                if (read == 0)
                {
                    return BodyHashResult.Ok(Convert.ToHexStringLower(hasher.GetHashAndReset()));
                }

                totalBytes += read;

                if (totalBytes > limit)
                {
                    return BodyHashResult.TooLarge;
                }

                hasher.AppendData(buffer, 0, read);
            }
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return BodyHashResult.TooLarge;
        }
        catch (IOException)
        {
            return BodyHashResult.ReadFailed;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);

            if (Request.Body.CanSeek)
            {
                Request.Body.Position = 0;
            }
        }
    }

    // The request target exactly as the calling node sent it, which is what it signed. A server that does not keep the
    // raw target, such as the test host, gets it rebuilt in the same escaped form.
    private string _Target()
    {
        var raw = Context.Features.Get<IHttpRequestFeature>()?.RawTarget;

        if (!string.IsNullOrEmpty(raw))
        {
            if (raw[0] == '/')
            {
                return raw;
            }

            if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute))
            {
                return absolute.PathAndQuery;
            }
        }

        return UriHelper.BuildRelative(Request.PathBase, Request.Path, Request.QueryString);
    }

    private bool _IsModuleRequest()
    {
        var basePath = dashboard.Value.BasePath.TrimEnd('/');

        return Request.Path.StartsWithSegments(basePath + "/api", StringComparison.OrdinalIgnoreCase);
    }

    // True when the host policy admits the node, false when its schemes authenticate the node but it denies it, and
    // null when they do not authenticate it.
    private async Task<bool?> _EvaluateHostPolicyAsync(string policyName)
    {
        var provider = Context.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>();
        var evaluator = Context.RequestServices.GetRequiredService<IPolicyEvaluator>();
        var policy = await provider.GetPolicyAsync(policyName).ConfigureAwait(false);

        if (policy is null)
        {
            return null;
        }

        // The evaluator replaces the request's user with the node's principal; the dashboard policy that called this
        // scheme sets its own user afterwards, so the original is put back rather than leaked.
        var user = Context.User;

        try
        {
            var authentication = await evaluator.AuthenticateAsync(policy, Context).ConfigureAwait(false);

            if (!authentication.Succeeded)
            {
                return null;
            }

            // IAuthorizationService, not the evaluator's AuthorizeAsync: this check runs inside authentication on the
            // node's behalf, and the host may decorate the evaluator to audit or explain the request's own denials. A
            // node the host policy denies is not a denial of this request.
            var authorization = await Context
                .RequestServices.GetRequiredService<IAuthorizationService>()
                .AuthorizeAsync(Context.User, Context, policy)
                .ConfigureAwait(false);

            return authorization.Succeeded;
        }
        finally
        {
            Context.User = user;
        }
    }

    private ClaimsPrincipal _Admit(string hop)
    {
        var forwarding = dashboard.Value.Forwarding;
        var asserted = string.Equals(
            Request.Headers[ForwardingProtocol.AccessHeader].ToString(),
            ForwardingProtocol.AccessOperate,
            StringComparison.Ordinal
        )
            ? DashboardForwardedAccess.Operate
            : DashboardForwardedAccess.View;
        var access = asserted < forwarding.ForwardedAccess ? asserted : forwarding.ForwardedAccess;

        var claims = new List<Claim>
        {
            new(ForwardingProtocol.AdmittedClaim, "true"),
            new(ForwardingProtocol.FromClaim, hop),
            new(
                ForwardingProtocol.AccessClaim,
                access == DashboardForwardedAccess.Operate
                    ? ForwardingProtocol.AccessOperate
                    : ForwardingProtocol.AccessView
            ),
        };

        // The serving node decided whether the operator may read payloads; anything but its exact "allowed" withholds them.
        if (
            string.Equals(
                Request.Headers[ForwardingProtocol.PayloadHeader].ToString(),
                ForwardingProtocol.PayloadAllowed,
                StringComparison.Ordinal
            )
        )
        {
            claims.Add(new Claim(ForwardingProtocol.PayloadClaim, ForwardingProtocol.PayloadAllowed));
        }

        var actor = _Actor();

        if (actor is not null)
        {
            var name = _FormatAdmittedName(actor, hop);
            claims.Add(new Claim(ClaimTypes.NameIdentifier, name));
            claims.Add(new Claim(ClaimTypes.Name, name));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
    }

    private string? _Actor()
    {
        var raw = Request.Headers[ForwardingProtocol.ActorHeader].ToString();

        if (raw.Length == 0)
        {
            return null;
        }

        string actor;

        try
        {
            actor = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return null;
        }

        // A placeholder names nobody, so the ledger could not say who ran a command; such a call stays read-only.
        if (
            !_IsName(actor, _MaxActorLength, allowSpaces: true)
            || string.Equals(actor, "anonymous", StringComparison.OrdinalIgnoreCase)
            || string.Equals(actor, "host-user", StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        return actor;
    }

    private static string? _NodeName(string raw)
    {
        if (raw.Length is 0 or > _MaxEscapedHopLength)
        {
            return null;
        }

        string name;

        try
        {
            name = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return null;
        }

        return _IsName(name, _MaxHopLength, allowSpaces: true) ? name : null;
    }

    private static string _FormatAdmittedName(string actor, string hop)
    {
        var maxHopLength = _MaxAdmittedNameLength - actor.Length - _ViaSeparator.Length;

        if (hop.Length <= maxHopLength)
        {
            return actor + _ViaSeparator + hop;
        }

        var prefixLength = maxHopLength - 1;

        if (prefixLength > 0 && char.IsHighSurrogate(hop[prefixLength - 1]))
        {
            prefixLength--;
        }

        return string.Concat(actor, _ViaSeparator, hop.AsSpan(0, prefixLength), "…");
    }

    // Control characters and Unicode line separators would let a name break a log or ledger line.
    private static bool _IsName(string value, int maxLength, bool allowSpaces = false)
    {
        return value.Length > 0
            && value.Length <= maxLength
            && !string.IsNullOrWhiteSpace(value)
            && !value.Any(c =>
                char.IsControl(c) || c is '\u2028' or '\u2029' || (!allowSpaces && char.IsWhiteSpace(c))
            );
    }

    private readonly record struct VerificationResult(string? Refusal, bool IsTooLarge, bool IsWrongNode)
    {
        public static VerificationResult Admitted => new(Refusal: null, IsTooLarge: false, IsWrongNode: false);

        public static VerificationResult TooLarge => new(Refusal: null, IsTooLarge: true, IsWrongNode: false);

        public static VerificationResult WrongNode => new(Refusal: null, IsTooLarge: false, IsWrongNode: true);

        public static VerificationResult Refused(string reason) => new(reason, IsTooLarge: false, IsWrongNode: false);
    }

    private readonly record struct BodyHashResult(string? Hash, bool IsTooLarge)
    {
        public static BodyHashResult TooLarge => new(Hash: null, IsTooLarge: true);

        public static BodyHashResult ReadFailed => new(Hash: null, IsTooLarge: false);

        public static BodyHashResult Ok(string hash) => new(hash, IsTooLarge: false);
    }
}
