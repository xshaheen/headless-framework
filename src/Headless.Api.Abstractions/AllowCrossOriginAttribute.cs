// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Exempts an MVC action or controller, or a Minimal API handler, from a surrounding same-origin guard: a
/// <c>RequireSameOrigin()</c> convention on its route group or on <c>MapControllers()</c>, or a
/// <c>[RequireSameOrigin]</c> on its controller. Use it on an endpoint another site posts to from the browser, such as
/// a payment or sign-in provider's callback.
/// </summary>
/// <remarks>
/// An attribute wins over a convention, and an action's attribute wins over its controller's, so
/// <c>[RequireSameOrigin]</c> on an action inside an exempted controller guards that action again. The exempted
/// endpoint gets no other protection from the guard: authenticate the callback by its own means, such as a signed
/// payload or a state parameter. It changes nothing about CORS.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AllowCrossOriginAttribute : Attribute, IAllowCrossOriginMetadata;
