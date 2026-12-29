// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Http;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Constants = Headless.Api.HeadlessProblemDetailsConstants;

namespace Headless.OpenApi;

/// <summary>
/// Describes the body of each known error response (400, 401, 403, 404, 408, 409, 412, 413, 422, 428, 429, 500, 501, 503)
/// with its typed Headless problem-details schema and a worked example under <c>application/problem+json</c>, and the
/// <c>Retry-After</c> header of 429 and 503.
/// </summary>
/// <remarks>
/// It types only responses the operation already declares, so it runs after the transformers that add responses: the
/// 401, 403, 400, 409, 412, 413, 428, and 429 ones and those of <see cref="Headless.Api.HttpContractMetadata"/>; a
/// transformer that adds a response after it, such as <see cref="TenantResolutionTransformer"/>, calls
/// <see cref="DescribeAsync"/>. The problem types are registered as shared components, so every operation
/// references one schema per status. A 400 the endpoint declared as <see cref="HttpValidationProblemDetails"/> gets
/// <see cref="BadRequestValidationProblemDetails"/>, the shape the validation filter writes. Other media types the
/// endpoint declared for the response keep their schema, and so does an <c>application/problem+json</c> body the endpoint
/// declared with its own problem type rather than <see cref="Microsoft.AspNetCore.Mvc.ProblemDetails"/> or
/// <see cref="HttpValidationProblemDetails"/>. The examples use the camelCase member names of the Headless web JSON
/// options; a test checks each one against its schema.
/// </remarks>
internal sealed class ProblemDetailsTransformer : IOpenApiOperationTransformer
{
    // Resolved component schema ids per document generation so subsequent operations reuse the registered component
    // reference directly instead of rebuilding and discarding the schema tree through every schema transformer.
    private static readonly ConditionalWeakTable<
        OpenApiDocument,
        ConcurrentDictionary<Type, string>
    > _ResolvedSchemaIds = [];

    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (operation.Responses is not { Count: > 0 } responses)
        {
            return;
        }

        foreach (var (statusCode, response) in responses)
        {
            if (response is OpenApiResponse concrete)
            {
                await DescribeAsync(statusCode, concrete, context, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Types one error response with its Headless problem-details schema and example, and adds its <c>Retry-After</c>
    /// header. A status with no known problem shape is left alone.
    /// </summary>
    /// <remarks>For a transformer that adds an error response after this one ran.</remarks>
    public static async Task DescribeAsync(
        string statusCode,
        OpenApiResponse response,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        if (
            !_Problems.TryGetValue(statusCode, out var problem)
            && !_TryGetMappedProblem(statusCode, context, out problem)
        )
        {
            return;
        }

        if (
            string.Equals(statusCode, OpenApiStatusCodes.BadRequest, StringComparison.Ordinal)
            && _DeclaresValidationProblem(context)
        )
        {
            problem = _ValidationProblem;
        }

        var content = response.Content ??= new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal);

        if (
            content.TryGetValue(ContentTypes.Applications.ProblemJson, out var declared)
            && declared.Schema is not null
            && _DeclaresOwnProblemType(context, statusCode, problem.SchemaType)
        )
        {
            _AddRetryAfterHeader(response, statusCode);

            return;
        }

        IOpenApiSchema schema;

        if (context.Document is { } document)
        {
            var resolvedIds = _ResolvedSchemaIds.GetOrCreateValue(document);

            if (
                resolvedIds.TryGetValue(problem.SchemaType, out var schemaId)
                && document.Components?.Schemas?.ContainsKey(schemaId) == true
            )
            {
                schema = new OpenApiSchemaReference(schemaId, document);
            }
            else
            {
                schema = await context.GetOrCreateSchemaAsync(
                    problem.SchemaType,
                    parameterDescription: null,
                    cancellationToken
                );
                schema = OpenApiSchemaComponents.Resolve(document, schema);

                if (schema is OpenApiSchemaReference { Reference.Id: { Length: > 0 } resolvedId })
                {
                    resolvedIds[problem.SchemaType] = resolvedId;
                }
            }
        }
        else
        {
            schema = await context.GetOrCreateSchemaAsync(
                problem.SchemaType,
                parameterDescription: null,
                cancellationToken
            );
        }

        // A declared media type that is a component reference is shared, so it is replaced by an inline one here.
        if (
            !content.TryGetValue(ContentTypes.Applications.ProblemJson, out var declaredMediaType)
            || declaredMediaType is not OpenApiMediaType mediaType
        )
        {
            mediaType = new OpenApiMediaType();
            content[ContentTypes.Applications.ProblemJson] = mediaType;
        }

        mediaType.Schema = schema;
        // A JSON node belongs to one parent, so every response gets its own copy.
        mediaType.Example = problem.Example.DeepClone();

        _AddRetryAfterHeader(response, statusCode);
    }

    // A status the application mapped its own failures to has no entry of its own, so it gets the base shape every
    // Headless problem shares. Only mapped statuses: another status an endpoint documents keeps whatever it declared.
    private static bool _TryGetMappedProblem(
        string statusCode,
        OpenApiOperationTransformerContext context,
        out (Type SchemaType, JsonObject Example) problem
    )
    {
        var mappings = context.ApplicationServices.GetService<IOptions<HeadlessProblemDetailsOptions>>()?.Value;

        if (
            mappings is null
            || !int.TryParse(statusCode, NumberStyles.None, CultureInfo.InvariantCulture, out var status)
            || !mappings.MappedStatusCodes.Contains(status)
        )
        {
            problem = default;
            return false;
        }

        problem = (
            typeof(HeadlessProblemDetails),
            _Example("about:blank", ReasonPhrases.GetReasonPhrase(status), status, "The request failed.")
        );

        return true;
    }

    // The Headless shape replaces only the generic problem types an endpoint declares by default (ProducesProblem(),
    // ProducesValidationProblem(), [ProducesResponseType<ProblemDetails>]) and the Headless type itself. A problem type
    // the endpoint chose describes the body it writes, so its schema and example stay.
    private static bool _DeclaresOwnProblemType(
        OpenApiOperationTransformerContext context,
        string statusCode,
        Type replacement
    )
    {
        return context.Description.SupportedResponseTypes.Any(responseType =>
            string.Equals(
                responseType.StatusCode.ToString(CultureInfo.InvariantCulture),
                statusCode,
                StringComparison.Ordinal
            )
            && responseType.Type is { } type
            && type != typeof(void)
            && type != typeof(Microsoft.AspNetCore.Mvc.ProblemDetails)
            && type != typeof(HttpValidationProblemDetails)
            && type != replacement
        );
    }

    // ProducesValidationProblem() and the AddValidation() filter declare the native validation problem, whose errors are
    // plain messages; the Headless 400 shape would describe a body the endpoint never writes.
    private static bool _DeclaresValidationProblem(OpenApiOperationTransformerContext context)
    {
        return context.Description.SupportedResponseTypes.Any(responseType =>
            responseType.StatusCode == StatusCodes.Status400BadRequest
            && responseType.Type is { } type
            && typeof(HttpValidationProblemDetails).IsAssignableFrom(type)
        );
    }

    // Both writers of a 429 (the rate limiter rejection and RateLimitedException) always send the header; a 503
    // sends it only when the server knows when to retry.
    private static void _AddRetryAfterHeader(OpenApiResponse response, string statusCode)
    {
        bool required;

        switch (statusCode)
        {
            case OpenApiStatusCodes.TooManyRequests:
                required = true;
                break;
            case OpenApiStatusCodes.ServiceUnavailable:
                required = false;
                break;
            default:
                return;
        }

        var headers = response.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.OrdinalIgnoreCase);

        if (
            headers.Keys.Any(name =>
                string.Equals(name, HttpHeaderNames.RetryAfter, StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return;
        }

        headers[HttpHeaderNames.RetryAfter] = new OpenApiHeader
        {
            Description = "The number of seconds to wait before retrying the request.",
            Required = required,
            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
        };
    }

    #region Examples

    // The example text is English on purpose: a document can be cached and served to every reader, so text resolved
    // under the culture of whichever request generated it first would reach readers of every other culture.

    private static readonly Dictionary<string, (Type SchemaType, JsonObject Example)> _Problems = new(
        StringComparer.Ordinal
    )
    {
        [OpenApiStatusCodes.BadRequest] = (
            typeof(BadRequestProblemDetails),
            _Example(
                Constants.Types.BadRequest,
                Constants.Titles.BadRequest,
                StatusCodes.Status400BadRequest,
                "The request could not be read. Its body is empty or malformed.",
                (
                    "error",
                    Error(
                        CommonErrorCodes.InvalidRequest,
                        "The request could not be read. Its body is empty or malformed."
                    )
                )
            )
        ),
        [OpenApiStatusCodes.Unauthorized] = (
            typeof(UnauthorizedProblemDetails),
            _Example(
                Constants.Types.Unauthorized,
                Constants.Titles.Unauthorized,
                StatusCodes.Status401Unauthorized,
                "You must be authenticated to access this resource.",
                ("error", Error(CommonErrorCodes.Unauthenticated, "You must be authenticated to access this resource."))
            )
        ),
        [OpenApiStatusCodes.Forbidden] = (
            typeof(ForbiddenProblemDetails),
            _Example(
                Constants.Types.Forbidden,
                Constants.Titles.Forbidden,
                StatusCodes.Status403Forbidden,
                "You do not have permission to access this resource.",
                ("error", Error(CommonErrorCodes.Forbidden, "You do not have permission to access this resource."))
            )
        ),
        [OpenApiStatusCodes.NotFound] = (
            typeof(EntityNotFoundProblemDetails),
            _Example(
                Constants.Types.EntityNotFound,
                Constants.Titles.EntityNotFound,
                StatusCodes.Status404NotFound,
                "The requested resource was not found.",
                ("error", Error(CommonErrorCodes.NotFound, "The requested resource was not found."))
            )
        ),
        [OpenApiStatusCodes.Conflict] = (
            typeof(ConflictProblemDetails),
            _Example(
                Constants.Types.Conflict,
                Constants.Titles.Conflict,
                StatusCodes.Status409Conflict,
                "The order is already closed.",
                ("error", Error("order:closed", "The order is already closed."))
            )
        ),
        [OpenApiStatusCodes.UnprocessableEntity] = (
            typeof(UnprocessableEntityProblemDetails),
            _Example(
                Constants.Types.UnprocessableEntity,
                Constants.Titles.UnprocessableEntity,
                StatusCodes.Status422UnprocessableEntity,
                "One or more validation errors occurred.",
                (
                    "errors",
                    new JsonObject
                    {
                        ["email"] = new JsonArray(
                            Error("auth:invalid_email_format", "The email address format is invalid."),
                            Error("auth:email_domain_not_allowed", "The domain of the email address is not allowed.")
                        ),
                        ["username"] = new JsonArray(
                            Error("auth:username_too_short", "The username must be at least 6 characters long.")
                        ),
                    }
                )
            )
        ),
        [OpenApiStatusCodes.PreconditionFailed] = (
            typeof(PreconditionFailedProblemDetails),
            _Example(
                Constants.Types.PreconditionFailed,
                Constants.Titles.PreconditionFailed,
                StatusCodes.Status412PreconditionFailed,
                "The resource no longer matches the precondition the request sent. Read it again, then retry.",
                (
                    "error",
                    Error(
                        CommonErrorCodes.PreconditionFailed,
                        "The resource no longer matches the precondition the request sent. Read it again, then retry."
                    )
                )
            )
        ),
        [OpenApiStatusCodes.PreconditionRequired] = (
            typeof(PreconditionRequiredProblemDetails),
            _Example(
                Constants.Types.PreconditionRequired,
                Constants.Titles.PreconditionRequired,
                StatusCodes.Status428PreconditionRequired,
                "A strong If-Match entity tag is required.",
                ("error", Error(GeneralErrors.Codes.IfMatchRequired, "A strong If-Match entity tag is required."))
            )
        ),
        [OpenApiStatusCodes.TooManyRequests] = (
            typeof(TooManyRequestsProblemDetails),
            _Example(
                Constants.Types.TooManyRequests,
                Constants.Titles.TooManyRequests,
                StatusCodes.Status429TooManyRequests,
                "Too many requests. Try again later.",
                ("retryAfter", 60),
                ("error", Error(CommonErrorCodes.RateLimited, "Too many requests. Try again later."))
            )
        ),
        [OpenApiStatusCodes.RequestTimeout] = (
            typeof(RequestTimeoutProblemDetails),
            _Example(
                Constants.Types.RequestTimeout,
                Constants.Titles.RequestTimeout,
                StatusCodes.Status408RequestTimeout,
                "The request timed out."
            )
        ),
        [OpenApiStatusCodes.PayloadTooLarge] = (
            typeof(PayloadTooLargeProblemDetails),
            _Example(
                Constants.Types.PayloadTooLarge,
                Constants.Titles.PayloadTooLarge,
                StatusCodes.Status413PayloadTooLarge,
                "The request payload is too large to process."
            )
        ),
        [OpenApiStatusCodes.InternalServerError] = (
            typeof(InternalServerErrorProblemDetails),
            _Example(
                Constants.Types.InternalError,
                Constants.Titles.InternalError,
                StatusCodes.Status500InternalServerError,
                "An error occurred while processing your request."
            )
        ),
        // A range covers statuses no rule predicts, so it gets the base shape every Headless problem shares; its example
        // shows one such status.
        [OpenApiStatusCodes.ClientErrorRange] = (
            typeof(HeadlessProblemDetails),
            _Example(
                Constants.Types.RequestTimeout,
                Constants.Titles.RequestTimeout,
                StatusCodes.Status408RequestTimeout,
                "The request timed out."
            )
        ),
        [OpenApiStatusCodes.ServerErrorRange] = (
            typeof(HeadlessProblemDetails),
            _Example(
                Constants.Types.InternalError,
                Constants.Titles.InternalError,
                StatusCodes.Status500InternalServerError,
                "An error occurred while processing your request."
            )
        ),
        [OpenApiStatusCodes.NotImplemented] = (
            typeof(NotImplementedProblemDetails),
            _Example(
                Constants.Types.NotImplemented,
                Constants.Titles.NotImplemented,
                StatusCodes.Status501NotImplemented,
                "This functionality is not implemented."
            )
        ),
        [OpenApiStatusCodes.ServiceUnavailable] = (
            typeof(ServiceUnavailableProblemDetails),
            _Example(
                Constants.Types.ServiceUnavailable,
                Constants.Titles.ServiceUnavailable,
                StatusCodes.Status503ServiceUnavailable,
                "The service is temporarily unavailable. Try again later.",
                ("retryAfter", 30),
                (
                    "error",
                    Error(CommonErrorCodes.Unavailable, "The service is temporarily unavailable. Try again later.")
                )
            )
        ),
    };

    // The native validation problem keeps its own title and carries no detail; the Headless normalization adds the rest.
    private static readonly (Type SchemaType, JsonObject Example) _ValidationProblem = (
        typeof(BadRequestValidationProblemDetails),
        _WithoutDetail(
            _Example(
                Constants.Types.BadRequest,
                "One or more validation errors occurred.",
                StatusCodes.Status400BadRequest,
                detail: "",
                (
                    "errors",
                    new JsonObject
                    {
                        ["name"] = new JsonArray("The name field is required."),
                        ["email"] = new JsonArray("The email field is not a valid e-mail address."),
                    }
                )
            )
        )
    );

    internal static JsonObject Error(string code, string message)
    {
        return new JsonObject { ["code"] = code, ["message"] = message };
    }

    private static JsonObject _WithoutDetail(JsonObject example)
    {
        example.Remove("detail");

        return example;
    }

    private static JsonObject _Example(
        string type,
        string title,
        int status,
        string detail,
        params (string Name, JsonNode? Value)[] members
    )
    {
        var example = new JsonObject
        {
            ["type"] = type,
            ["title"] = title,
            ["status"] = status,
            ["detail"] = detail,
            ["instance"] = "/public/some-endpoint",
        };

        foreach (var (name, value) in members)
        {
            example[name] = value;
        }

        example["traceId"] = "<trace-id>";
        example["buildNumber"] = "<version>";
        example["commitNumber"] = "<commit>";
        example["timestamp"] = "2024-01-01T12:00:00+00:00";

        return example;
    }

    #endregion
}
