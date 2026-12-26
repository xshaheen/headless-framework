// Copyright (c) Mahmoud Shaheen. All rights reserved.

// Context for the examples in docs/llms/api/errors-and-localization.md: the namespaces of the Headless packages the
// guide documents and placeholder application types the examples name but do not declare. An example that declares a
// type of the same name uses its own.

global using Headless.Api;
global using Headless.Primitives;

namespace DocsPrelude
{
    public abstract partial class Ambient
    {
        protected static IResult GetProduct(int id) => Results.Ok();
    }

    public sealed class ProductCatalog
    {
        public object? Find(int id) => null;
    }

    /// <summary>Stands in for the application's own localization resource marker.</summary>
    public sealed class AppErrors;

    public sealed class PaymentDeclinedException(string reason) : Exception
    {
        public string Reason { get; } = reason;
    }

    public sealed record QuotaExceededError : CustomError
    {
        public override string Code => "billing:quota_exceeded";

        public override string Message => "Quota exceeded.";
    }
}
