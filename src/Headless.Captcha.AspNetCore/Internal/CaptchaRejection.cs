// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Captcha.Internal;

/// <summary>Why a request was refused, and the status code to refuse it with.</summary>
internal sealed record CaptchaRejection(int StatusCode, ErrorDescriptor Error);
