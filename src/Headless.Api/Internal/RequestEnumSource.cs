// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Where a request carries an enum value outside its body.</summary>
internal enum RequestEnumSource
{
    Route = 1,
    Query = 2,
    Header = 3,
    Form = 4,
}
