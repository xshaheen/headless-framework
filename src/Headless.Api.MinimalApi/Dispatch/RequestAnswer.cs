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

    public static RequestAnswer Of(RouteHandlerBuilder builder)
    {
        return _Mapped.TryGetValue(builder, out var answer)
            ? answer
            : throw new InvalidOperationException(
                "Created, Accepted, WithDataEnvelope, and RequireIfMatch with a member apply only to an endpoint mapped "
                    + "for a mediator request, such as MapPost<TRequest>. In a handler, return "
                    + "result.ToCreatedHttpResult(...) or result.ToAcceptedHttpResult(), wrap the value in a "
                    + "DataEnvelope<T> yourself, and read the version from IIfMatchContext."
            );
    }

    /// <summary>Throws when the endpoint is mapped for another request than <paramref name="expected"/>.</summary>
    public void EnsureRequest(Type expected)
    {
        if (request != expected)
        {
            throw new InvalidOperationException(
                $"The endpoint is mapped for '{request}', so it cannot take a member of '{expected}' from If-Match."
            );
        }
    }

    public void Attach(RouteHandlerBuilder builder, MethodInfo handler)
    {
        _Mapped.Add(builder, this);
        builder.Add(endpoint =>
        {
            // The conventions of the route groups have already run, so their metadata is here.
            if (endpoint.Metadata.Any(static metadata => metadata is DataEnvelopeMetadata))
            {
                UseDataEnvelope();
            }

            Describe(handler, endpoint);
        });
    }

    public abstract void UseCreated<TResponse>(Func<TResponse, string> location);

    public abstract void UseAccepted();

    public abstract void UseAccepted<TResponse>(Func<TResponse, string> location);

    /// <summary>Puts the value in a <see cref="DataEnvelope{T}"/>. It changes nothing when there is no value.</summary>
    public abstract void UseDataEnvelope();

    private protected abstract void Describe(MethodInfo handler, EndpointBuilder endpoint);

    // The typed result states its own status and schema, so nothing here repeats them.
    private static Action<MethodInfo, EndpointBuilder> _Describe<TResult>()
        where TResult : IEndpointMetadataProvider => TResult.PopulateMetadata;

    private InvalidOperationException _Mismatch(Type location, string returned) =>
        new(
            $"The location of '{request}' is built from '{location}', but the handler of the request returns {returned}."
        );

    internal sealed class NoValue(Type request) : RequestAnswer(request)
    {
        private Func<Result, IResult> _answer = static result => result.ToHttpResult();
        private Action<MethodInfo, EndpointBuilder> _describe = _Describe<NoContent>();

        public IResult Of(Result result) => _answer(result);

        public override void UseCreated<TResponse>(Func<TResponse, string> location) =>
            throw _Mismatch(typeof(TResponse), "no value");

        public override void UseAccepted()
        {
            _answer = static result => result.ToAcceptedHttpResult();
            _describe = _Describe<Accepted>();
        }

        public override void UseAccepted<TResponse>(Func<TResponse, string> location) =>
            throw _Mismatch(typeof(TResponse), "no value");

        public override void UseDataEnvelope() { }

        private protected override void Describe(MethodInfo handler, EndpointBuilder endpoint) =>
            _describe(handler, endpoint);
    }

    internal sealed class Value<T>(Type request) : RequestAnswer(request)
        where T : notnull
    {
        private Shape _plain = new(static result => result.ToHttpResult(), _Describe<Ok<T>>());

        private Shape _enveloped = new(static result => _Wrap(result).ToHttpResult(), _Describe<Ok<DataEnvelope<T>>>());

        // The order of WithDataEnvelope and Created on an endpoint must not matter, so both shapes are kept.
        private bool _usesEnvelope;

        private Shape Current => _usesEnvelope ? _enveloped : _plain;

        public IResult Of(Result<T> result) => Current.Answer(result);

        public override void UseCreated<TResponse>(Func<TResponse, string> location)
        {
            var typed = _Typed(location);
            _plain = new(result => result.ToCreatedHttpResult(typed), _Describe<Created<T>>());
            _enveloped = new(
                result => _Wrap(result).ToCreatedHttpResult(envelope => typed(envelope.Data)),
                _Describe<Created<DataEnvelope<T>>>()
            );
        }

        public override void UseAccepted()
        {
            _plain = new(static result => result.ToAcceptedHttpResult(), _Describe<Accepted<T>>());
            _enveloped = new(
                static result => _Wrap(result).ToAcceptedHttpResult(),
                _Describe<Accepted<DataEnvelope<T>>>()
            );
        }

        public override void UseAccepted<TResponse>(Func<TResponse, string> location)
        {
            var typed = _Typed(location);
            _plain = new(result => result.ToAcceptedHttpResult(typed), _Describe<Accepted<T>>());
            _enveloped = new(
                result => _Wrap(result).ToAcceptedHttpResult(envelope => typed(envelope.Data)),
                _Describe<Accepted<DataEnvelope<T>>>()
            );
        }

        public override void UseDataEnvelope() => _usesEnvelope = !DataEnvelopeMetadata.IsEnvelope(typeof(T));

        private protected override void Describe(MethodInfo handler, EndpointBuilder endpoint) =>
            Current.Describe(handler, endpoint);

        private static Result<DataEnvelope<T>> _Wrap(Result<T> result) =>
            result.Map(static value => new DataEnvelope<T>(value));

        // A function of a base type of T is a function of T too.
        private Func<T, string> _Typed<TResponse>(Func<TResponse, string> location) =>
            location as Func<T, string> ?? throw _Mismatch(typeof(TResponse), $"'{typeof(T)}'");

        private sealed record Shape(Func<Result<T>, IResult> Answer, Action<MethodInfo, EndpointBuilder> Describe);
    }
}
