// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Http;

namespace Headless.Idempotency;

/// <summary>
/// Reads the active <see cref="IdempotentAdmission" /> from the current <see cref="HttpContext" />'s
/// <see cref="IHttpIdempotencyContext" /> feature.
/// </summary>
internal sealed class HttpIdempotencyAdmissionAccessor(IHttpContextAccessor httpContextAccessor)
    : IIdempotencyAdmissionAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor = Argument.IsNotNull(httpContextAccessor);

    public IdempotentAdmission? Admission => _httpContextAccessor.HttpContext?.GetHttpIdempotencyContext()?.Admission;
}
