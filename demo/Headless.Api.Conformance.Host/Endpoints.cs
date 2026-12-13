// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Idempotency;
using Headless.Security;
using HeaderUtilities = Microsoft.Net.Http.Headers.HeaderUtilities;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;

namespace ConformanceHost;

/// <summary>
/// The reference sign-in protocol the web client supports: a password sign-in that returns a bearer token and sets an
/// httpOnly refresh cookie, and a refresh that rotates both. An expired token answers 401 with
/// <c>WWW-Authenticate: Bearer error="invalid_token"</c>, which the JWT bearer handler writes.
/// </summary>
public static class AuthEndpoints
{
    public const string RefreshCookieName = "conformance_refresh";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/auth").RequireCors(HeadlessCorsConstants.RestrictedCors);

        auth.MapPost(
            "/sign-in",
            (
                SignInRequest request,
                ConformanceSettings settings,
                TokenService tokens,
                HttpContext context,
                IProblemDetailsCreator problems
            ) =>
            {
                if (
                    !string.Equals(request.UserName, settings.UserName, StringComparison.Ordinal)
                    || !string.Equals(request.Password, settings.Password, StringComparison.Ordinal)
                )
                {
                    return Results.Problem(problems.Unauthorized());
                }

                return _Grant(tokens.Issue(request.UserName), settings, context);
            }
        );

        auth.MapPost(
            "/refresh",
            (ConformanceSettings settings, TokenService tokens, HttpContext context, IProblemDetailsCreator problems) =>
            {
                if (
                    !context.Request.Cookies.TryGetValue(RefreshCookieName, out var refreshToken)
                    || !tokens.TryRefresh(refreshToken, out var pair)
                )
                {
                    context.Response.Cookies.Delete(RefreshCookieName, _CookieOptions(context, expires: null));

                    return Results.Problem(problems.Unauthorized());
                }

                return _Grant(pair, settings, context);
            }
        );

        app.MapGet(
                "/me",
                (HttpContext context) =>
                    Results.Ok(new { userName = context.User.FindFirst(UserClaimTypes.Name)?.Value })
            )
            .RequireAuthorization()
            .RequireCors(HeadlessCorsConstants.RestrictedCors);
    }

    private static IResult _Grant(TokenPair pair, ConformanceSettings settings, HttpContext context)
    {
        context.Response.Cookies.Append(
            RefreshCookieName,
            pair.RefreshToken,
            _CookieOptions(context, pair.RefreshTokenExpiresAt)
        );

        return Results.Ok(
            new TokenResponse(pair.AccessToken, "Bearer", (int)settings.AccessTokenLifetime.TotalSeconds)
        );
    }

    // SameSite=Strict holds across ports: two localhost origins are the same site, so the browser lane still sends it.
    private static CookieOptions _CookieOptions(HttpContext context, DateTimeOffset? expires) =>
        new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/auth",
            Expires = expires,
        };
}

public sealed record SignInRequest(string UserName, string Password);

public sealed record TokenResponse(string AccessToken, string TokenType, int ExpiresIn);

/// <summary>A resource with an entity tag and a write that requires <c>If-Match</c>: 428 without it, 412 when stale.</summary>
public static class NoteEndpoints
{
    private const string _GetNoteOperationId = "GetNotesById";

    public static void MapNoteEndpoints(this IEndpointRouteBuilder app)
    {
        var notes = app.MapGroup("/notes").RequireAuthorization().RequireCors(HeadlessCorsConstants.RestrictedCors);

        notes
            .MapPost(
                "",
                (NoteRequest request, NoteStore store) =>
                {
                    var note = store.Create(request.Text);

                    return Results.Created($"/notes/{note.Id}", note);
                }
            )
            .WithEntityTag();

        notes
            .MapGet(
                "/{id:guid}",
                (Guid id, NoteStore store) => store.Find(id) is { } note ? Results.Ok(note) : Results.NotFound()
            )
            .WithOperationId(_GetNoteOperationId)
            .WithEntityTag();

        notes
            .MapPut(
                "/{id:guid}",
                (Guid id, NoteRequest request, IIfMatchContext ifMatch, NoteStore store) =>
                    store.Update(id, request.Text, ifMatch.GetRequiredEntityTag()) is { } note
                        ? Results.Ok(note)
                        : Results.NotFound()
            )
            .RequireIfMatch()
            .WithEntityTagSource(_GetNoteOperationId)
            .WithEntityTag();
    }
}

public sealed record NoteRequest(string Text);

/// <summary>
/// An idempotent write on the in-memory store. <c>delayMs</c> holds the request open, so a concurrent request with the
/// same key meets the in-flight 409 and its <c>Retry-After</c>.
/// </summary>
public static class OrderEndpoints
{
    private static readonly TimeSpan _MaxDelay = TimeSpan.FromSeconds(30);

    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/orders",
                async (OrderRequest request, CancellationToken cancellationToken) =>
                {
                    if (request.DelayMs is > 0)
                    {
                        var delay = TimeSpan.FromMilliseconds(request.DelayMs.Value);
                        await Task.Delay(delay < _MaxDelay ? delay : _MaxDelay, cancellationToken);
                    }

                    var order = new OrderView(Guid.CreateVersion7(), request.Item);

                    return Results.Created($"/orders/{order.Id}", order);
                }
            )
            .RequireIdempotencyKey()
            .RequireAuthorization()
            .RequireCors(HeadlessCorsConstants.RestrictedCors);
    }
}

public sealed record OrderRequest(string Item, int? DelayMs = null);

public sealed record OrderView(Guid Id, string Item);

/// <summary>Echoes a multipart form, the boundary the request declared included, so a client can check its encoding.</summary>
public static class UploadEndpoints
{
    public static void MapUploadEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/uploads",
                async (HttpRequest request, CancellationToken cancellationToken) =>
                {
                    if (!request.HasFormContentType)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType);
                    }

                    var form = await request.ReadFormAsync(cancellationToken);
                    var boundary = HeaderUtilities
                        .RemoveQuotes(MediaTypeHeaderValue.Parse(request.ContentType).Boundary)
                        .ToString();

                    return Results.Ok(
                        new UploadEcho(
                            request.ContentType!,
                            boundary,
                            form.ToDictionary(
                                field => field.Key,
                                field => field.Value.ToString(),
                                StringComparer.Ordinal
                            ),
                            [
                                .. form.Files.Select(file => new UploadedFile(
                                    file.Name,
                                    file.FileName,
                                    file.ContentType,
                                    file.Length
                                )),
                            ]
                        )
                    );
                }
            )
            .RequireAuthorization()
            .RequireCors(HeadlessCorsConstants.RestrictedCors);
    }
}

public sealed record UploadEcho(
    string ContentType,
    string Boundary,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<UploadedFile> Files
);

public sealed record UploadedFile(string Name, string FileName, string ContentType, long Length);

/// <summary>Endpoints that answer the framework's own 422, 409, and 429 problem documents.</summary>
public static class ProblemEndpoints
{
    public const string RateLimitPolicy = "conformance-one-per-hour";

    public static void MapProblemEndpoints(this IEndpointRouteBuilder app)
    {
        var problems = app.MapGroup("/problems").RequireCors(HeadlessCorsConstants.RestrictedCors);

        // 422 with errors[field][].code from the validator's rules.
        problems.MapPost("/validation", (ValidatedRequest request) => Results.Ok(request)).ValidateArguments();

        // 409 with errors[].code g:concurrency_failure: a conflict lists its errors. The declaration puts the code in the
        // operation's x-headless-problem-codes.
        problems
            .MapPost(
                "/conflict",
                () =>
                {
                    throw new ConflictException(GeneralMessageDescriber.ConcurrencyFailure());
                }
            )
            .ProducesErrorCode(StatusCodes.Status409Conflict, GeneralErrorCodes.ConcurrencyFailure);

        // 200 once per hour, then 429 with error.code g:rate_limit_exceeded and Retry-After.
        problems.MapGet("/rate-limited", () => Results.Ok()).RequireRateLimiting(RateLimitPolicy);
    }
}

public sealed record ValidatedRequest(string Name);

public sealed class ValidatedRequestValidator : AbstractValidator<ValidatedRequest>
{
    public ValidatedRequestValidator()
    {
        RuleFor(request => request.Name).NotEmpty().MinimumLength(3);
    }
}
