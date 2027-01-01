// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Mediator.Internal;

/// <summary>
/// What a log entry says about a response. Every response is a result, whose own type name and properties say nothing
/// about what the handler returned.
/// </summary>
internal static class LoggedResponse
{
    /// <summary>The name of the value type, or of <see cref="Result"/> for a response without a value.</summary>
    public static string NameOf<TResponse>()
        where TResponse : IResultFactory<TResponse>
    {
        return TResponse.AcceptType(TypeNameReader.Instance);
    }

    /// <summary>The value of a successful response, or the error of a failed one.</summary>
    public static object ContentOf<TResponse>(TResponse response)
        where TResponse : IResultFactory<TResponse>
    {
        // Reading an unassigned result throws, and its text already says that it is one. The entry must not hide what the
        // caller does with it.
        if (EqualityComparer<TResponse>.Default.Equals(response, default))
        {
            return response;
        }

        return response.TryGetError(out var error) ? error : TResponse.AcceptType(new ValueReader(response));
    }

    private sealed class TypeNameReader : IResultTypeVisitor<string>
    {
        public static readonly TypeNameReader Instance = new();

        public string VisitNoValue()
        {
            return nameof(Result);
        }

        public string VisitValue<T>()
            where T : notnull
        {
            return typeof(T).Name;
        }
    }

    private sealed class ValueReader(object response) : IResultTypeVisitor<object>
    {
        public object VisitNoValue()
        {
            return response;
        }

        public object VisitValue<T>()
            where T : notnull
        {
            return ((Result<T>)response).GetValueOrThrow();
        }
    }
}
