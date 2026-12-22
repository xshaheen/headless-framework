// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Internal;

internal enum RowLockStrength
{
    Update = 0,
    NoKeyUpdate = 1,
    Share = 2,
}
