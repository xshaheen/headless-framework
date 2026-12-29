// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;

namespace Headless.Features;

internal sealed class FeatureRequirement : IAuthorizationRequirement;

internal sealed class FeatureCheckDisabledRequirement : IAuthorizationRequirement;
