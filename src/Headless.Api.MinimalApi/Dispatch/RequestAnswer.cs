// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;

namespace Headless.Api;

/// <summary>What a mapped request answers on success, and how the API document describes it.</summary>
internal abstract class RequestAnswer(Type request)
{
    // A builder exposes nothing of its endpoint until the app builds it. Looking the answer up here makes a wrong
    // Created or Accepted call throw where it is written.
    private static readonly ConditionalWeakTable<RouteHandlerBuilder, RequestAnswer> _Mapped = [];

    private Action<MethodInfo, EndpointBuilder>? _describe;

    public static RequestAnswer Of(RouteHandlerBuilder builder)
    {
        return _Mapped.TryGetValue(builder, out var answer)
            ? answer
            : throw new InvalidOperationException(
                "Created and Accepted apply only to an endpoint mapped for a mediator request, such as MapPost<TRequest>. "
                    + "In a handler, return result.ToCreatedHttpResult(...) or result.ToAcceptedHttpResult()."
            );
    }

    public void Attach(RouteHandlerBuilder builder, MethodInfo handler)
    {
        _Mapped.Add(builder, this);
        builder.Add(endpoint => _describe!(handler, endpoint));
    }

    public abstract void UseCreated<TResponse>(Func<TResponse, string> location);

    public abstract void UseAccepted();

    public abstract void UseAccepted<TResponse>(Func<TResponse, string> location);

    // The typed result states its own status and schema, so nothing here repeats them.
    private protected void Describe<TResult>()
        where TResult : IEndpointMetadataProvider => _describe = TResult.PopulateMetadata;

    private InvalidOperationException _Mismatch(Type location, string returned) =>
        new(
            $"The location of '{request}' is built from '{location}', but the handler of the request returns {returned}."
        );

    internal sealed class NoValue : RequestAnswer
    {
        private Func<Result, IResult> _answer = static result => result.ToHttpResult();

        public NoValue(Type request)
            : base(request)
        {
            Describe<NoContent>();
        }

        public IResult Of(Result result) => _answer(result);

        public override void UseCreated<TResponse>(Func<TResponse, string> location) =>
            throw _Mismatch(typeof(TResponse), "no value");

        public override void UseAccepted()
        {
            _answer = static result => result.ToAcceptedHttpResult();
            Describe<Accepted>();
        }

        public override void UseAccepted<TResponse>(Func<TResponse, string> location) =>
            throw _Mismatch(typeof(TResponse), "no value");
    }

    internal sealed class Value<T> : RequestAnswer
        where T : notnull
    {
        private Func<Result<T>, IResult> _answer = static result => result.ToHttpResult();

        public Value(Type request)
            : base(request)
        {
            Describe<Ok<T>>();
        }

        public IResult Of(Result<T> result) => _answer(result);

        public override void UseCreated<TResponse>(Func<TResponse, string> location)
        {
            var typed = _Typed(location);
            _answer = result => result.ToCreatedHttpResult(typed);
            Describe<Created<T>>();
        }

        public override void UseAccepted()
        {
            _answer = static result => result.ToAcceptedHttpResult();
            Describe<Accepted<T>>();
        }

        public override void UseAccepted<TResponse>(Func<TResponse, string> location)
        {
            var typed = _Typed(location);
            _answer = result => result.ToAcceptedHttpResult(typed);
            Describe<Accepted<T>>();
        }

        // A function of a base type of T is a function of T too.
        private Func<T, string> _Typed<TResponse>(Func<TResponse, string> location) =>
            location as Func<T, string> ?? throw _Mismatch(typeof(TResponse), $"'{typeof(T)}'");
    }
}
