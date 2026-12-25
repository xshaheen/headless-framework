// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Headless.Jobs;

/// <summary>
/// Stores the instants a Jobs table compares and sorts by in UTC, so a caller may pass any offset: PostgreSQL accepts
/// only offset zero, and every store hands back one text for one instant.
/// </summary>
internal sealed class JobsInstantConverter()
    : ValueConverter<DateTimeOffset, DateTimeOffset>(
        static value => value.ToUniversalTime(),
        static value => value.ToUniversalTime()
    );
