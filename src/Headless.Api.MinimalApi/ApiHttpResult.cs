// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;

#pragma warning disable CA1000 // IEndpointMetadataProvider requires a static member on the returned generic type.
namespace Headless.Api;

/// <summary>
/// Executes a <see cref="Result"/> as 204 No Content, or as the error's problem-details response, and publishes the
/// success response to endpoint metadata.
/// </summary>
/// <remarks>
/// The problem body is built when the result executes, from the request's <see cref="IProblemDetailsCreator"/>, so
/// endpoints never inject the creator.
/// </remarks>
public sealed class ApiHttpResult : IResult, IEndpointMetadataProvider, IStatusCodeHttpResult, IResultOutcome
{
    // A success carries nothing, so every request shares it.
    internal static readonly ApiHttpResult NoContent = new();

    // A missing body error carries only the singleton error descriptor, so every request shares it.
    internal static readonly ApiHttpResult MalformedRequest = new(MalformedRequestError.Instance);

    private readonly Error? _error;

    private ApiHttpResult() { }

    internal ApiHttpResult(Error error)
    {
        _error = error;
    }

    int? IStatusCodeHttpResult.StatusCode =>
        _error is null ? StatusCodes.Status204NoContent : ErrorProblemResponse.GetStatusCode(_error);

    bool IResultOutcome.IsSuccess => _error is null;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;

        return error is not null;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The result is a failure and no <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        return _error is not null
            ? ErrorProblemResponse.ExecuteAsync(httpContext, _error)
            : TypedResults.NoContent().ExecuteAsync(httpContext);
    }

    /// <summary>Publishes the success response for OpenAPI discovery.</summary>
    /// <param name="method">The endpoint method that returns this result.</param>
    /// <param name="builder">The endpoint builder receiving response metadata.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        Argument.IsNotNull(method);
        Argument.IsNotNull(builder);
        SuccessResponseMetadata.PopulateBodyless(builder, StatusCodes.Status204NoContent);
    }
}

/// <summary>
/// Executes a <see cref="Result{T}"/> as 200 OK with its value, or as the error's problem-details response, and
/// publishes the success response to endpoint metadata. <see cref="ApiHttpResult"/> is the form without a value.
/// </summary>
/// <typeparam name="T">The success value type.</typeparam>
/// <remarks>
/// The problem body is built when the result executes, from the request's <see cref="IProblemDetailsCreator"/>, so
/// endpoints never inject the creator. <see cref="IValueHttpResult.Value"/> is the success value, and
/// <see langword="null"/> for a failure.
/// </remarks>
public sealed class ApiHttpResult<T>
    : IResult,
        IEndpointMetadataProvider,
        IStatusCodeHttpResult,
        IValueHttpResult,
        IResultOutcome
{
    private readonly T? _value;
    private readonly Error? _error;

    // A handler that returns its value directly, without a Result<T>, may return null, which Result<T> refuses.
    internal ApiHttpResult(T? value)
    {
        _value = value;
    }

    internal ApiHttpResult(Error error)
    {
        _error = error;
    }

    int? IStatusCodeHttpResult.StatusCode =>
        _error is null ? StatusCodes.Status200OK : ErrorProblemResponse.GetStatusCode(_error);

    object? IValueHttpResult.Value => _error is not null ? null : _value;

    bool IResultOutcome.IsSuccess => _error is null;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;

        return error is not null;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The result is a failure and no <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        if (_error is not null)
        {
            return ErrorProblemResponse.ExecuteAsync(httpContext, _error);
        }

        return TypedResults.Ok(_value).ExecuteAsync(httpContext);
    }

    /// <summary>Publishes the success response for OpenAPI discovery.</summary>
    /// <param name="method">The endpoint method that returns this result.</param>
    /// <param name="builder">The endpoint builder receiving response metadata.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        Argument.IsNotNull(method);
        Argument.IsNotNull(builder);
        SuccessResponseMetadata.Populate(builder, StatusCodes.Status200OK, typeof(T));
    }
}

/// <summary>
/// Executes a <see cref="Result{T}"/> as 201 Created with its value and a <c>Location</c> field, or as the error's
/// problem-details response, and publishes the success response to endpoint metadata.
/// </summary>
/// <typeparam name="T">The created resource type.</typeparam>
/// <remarks>
/// The problem body is built when the result executes, from the request's <see cref="IProblemDetailsCreator"/>, so
/// endpoints never inject the creator. <see cref="IValueHttpResult.Value"/> is the success value, and
/// <see langword="null"/> for a failure.
/// </remarks>
public sealed class ApiCreatedHttpResult<T>
    : IResult,
        IEndpointMetadataProvider,
        IStatusCodeHttpResult,
        IValueHttpResult,
        IResultOutcome
{
    private readonly T? _value;
    private readonly Error? _error;

    // A handler that returns its value directly, without a Result<T>, may return null, which Result<T> refuses.
    internal ApiCreatedHttpResult(T? value, string? location)
    {
        _value = value;
        Location = location;
    }

    internal ApiCreatedHttpResult(Error error)
    {
        _error = error;
    }

    /// <summary>
    /// The <c>Location</c> of the response, or <see langword="null"/> for a failure or when none was given.
    /// </summary>
    public string? Location { get; }

    int? IStatusCodeHttpResult.StatusCode =>
        _error is null ? StatusCodes.Status201Created : ErrorProblemResponse.GetStatusCode(_error);

    object? IValueHttpResult.Value => _error is not null ? null : _value;

    bool IResultOutcome.IsSuccess => _error is null;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;

        return error is not null;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The result is a failure and no <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        if (_error is not null)
        {
            return ErrorProblemResponse.ExecuteAsync(httpContext, _error);
        }

        return TypedResults.Created(Location, _value).ExecuteAsync(httpContext);
    }

    /// <summary>Publishes the success response for OpenAPI discovery.</summary>
    /// <param name="method">The endpoint method that returns this result.</param>
    /// <param name="builder">The endpoint builder receiving response metadata.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        Argument.IsNotNull(method);
        Argument.IsNotNull(builder);
        SuccessResponseMetadata.Populate(builder, StatusCodes.Status201Created, typeof(T));
    }
}

/// <summary>
/// Executes a <see cref="Result"/> as 202 Accepted without a body, and with a <c>Location</c> field when one was given,
/// or as the error's problem-details response, and publishes the success response to endpoint metadata.
/// </summary>
/// <remarks>
/// Use it when the work continues after the response, such as an enqueued job or published message; the
/// <c>Location</c> field tells the client where to follow it.
/// The problem body is built when the result executes, from the request's <see cref="IProblemDetailsCreator"/>, so
/// endpoints never inject the creator.
/// </remarks>
public sealed class ApiAcceptedHttpResult : IResult, IEndpointMetadataProvider, IStatusCodeHttpResult, IResultOutcome
{
    // A success without a location carries nothing, so every request shares it.
    internal static readonly ApiAcceptedHttpResult NoLocation = new(location: null);

    private readonly Error? _error;

    internal ApiAcceptedHttpResult(string? location)
    {
        Location = location;
    }

    internal ApiAcceptedHttpResult(Error error)
    {
        _error = error;
    }

    /// <summary>
    /// The <c>Location</c> of the response, or <see langword="null"/> for a failure or when none was given.
    /// </summary>
    public string? Location { get; }

    int? IStatusCodeHttpResult.StatusCode =>
        _error is null ? StatusCodes.Status202Accepted : ErrorProblemResponse.GetStatusCode(_error);

    bool IResultOutcome.IsSuccess => _error is null;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;

        return error is not null;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The result is a failure and no <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        return _error is not null
            ? ErrorProblemResponse.ExecuteAsync(httpContext, _error)
            : TypedResults.Accepted(Location).ExecuteAsync(httpContext);
    }

    /// <summary>Publishes the success response for OpenAPI discovery.</summary>
    /// <param name="method">The endpoint method that returns this result.</param>
    /// <param name="builder">The endpoint builder receiving response metadata.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        Argument.IsNotNull(method);
        Argument.IsNotNull(builder);
        SuccessResponseMetadata.PopulateBodyless(builder, StatusCodes.Status202Accepted);
    }
}

/// <summary>
/// Executes a <see cref="Result{T}"/> as 202 Accepted with its value, and a <c>Location</c> field when one was given, or
/// as the error's problem-details response, and publishes the success response to endpoint metadata.
/// <see cref="ApiAcceptedHttpResult"/> is the form without a value.
/// </summary>
/// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
/// <remarks>
/// Use it when the work continues after the response, such as an enqueued job or published message; the value and the
/// <c>Location</c> field tell the client where to follow it.
/// The problem body is built when the result executes, from the request's <see cref="IProblemDetailsCreator"/>, so
/// endpoints never inject the creator. <see cref="IValueHttpResult.Value"/> is the success value, and
/// <see langword="null"/> for a failure.
/// </remarks>
public sealed class ApiAcceptedHttpResult<T>
    : IResult,
        IEndpointMetadataProvider,
        IStatusCodeHttpResult,
        IValueHttpResult,
        IResultOutcome
{
    private readonly T? _value;
    private readonly Error? _error;

    // A handler that returns its value directly, without a Result<T>, may return null, which Result<T> refuses.
    internal ApiAcceptedHttpResult(T? value, string? location)
    {
        _value = value;
        Location = location;
    }

    internal ApiAcceptedHttpResult(Error error)
    {
        _error = error;
    }

    /// <summary>
    /// The <c>Location</c> of the response, or <see langword="null"/> for a failure or when none was given.
    /// </summary>
    public string? Location { get; }

    int? IStatusCodeHttpResult.StatusCode =>
        _error is null ? StatusCodes.Status202Accepted : ErrorProblemResponse.GetStatusCode(_error);

    object? IValueHttpResult.Value => _error is not null ? null : _value;

    bool IResultOutcome.IsSuccess => _error is null;

    bool IResultOutcome.TryGetError([MaybeNullWhen(false)] out Error error)
    {
        error = _error;

        return error is not null;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The result is a failure and no <see cref="IProblemDetailsCreator"/> is registered.</exception>
    public Task ExecuteAsync(HttpContext httpContext)
    {
        Argument.IsNotNull(httpContext);

        if (_error is not null)
        {
            return ErrorProblemResponse.ExecuteAsync(httpContext, _error);
        }

        return TypedResults.Accepted(Location, _value).ExecuteAsync(httpContext);
    }

    /// <summary>Publishes the success response for OpenAPI discovery.</summary>
    /// <param name="method">The endpoint method that returns this result.</param>
    /// <param name="builder">The endpoint builder receiving response metadata.</param>
    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder)
    {
        Argument.IsNotNull(method);
        Argument.IsNotNull(builder);
        SuccessResponseMetadata.Populate(builder, StatusCodes.Status202Accepted, typeof(T));
    }
}
