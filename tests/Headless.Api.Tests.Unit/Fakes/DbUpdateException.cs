// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Test stand-in for EF Core's <c>DbUpdateException</c>, so <c>Headless.Api.Tests.Unit</c> can verify
/// <see cref="Headless.Api.HeadlessProblemDetailsOptions"/> rejects it without referencing EF Core.
/// </summary>
internal sealed class DbUpdateException : Exception;
